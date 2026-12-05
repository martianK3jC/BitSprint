using System.Buffers.Text;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;
using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using AccountFixture = BitSprint.IntegrationTests.FoundationTestHost.AccountFixture;
using Xunit;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class AccountFlowTests : IAsyncLifetime
{
    private const string RegisterPath = "/Account/Register";
    private const string ResendPath = "/Account/ResendEmailConfirmation";
    private const string LoginPath = "/Account/Login?returnUrl=%2Fauth";
    private const string ConfirmPath = "/Account/ConfirmEmail";

    private readonly CaptureEmailSender mail = new();
    private readonly TestClock clock = new();
    private readonly string password = $"B!{Guid.NewGuid():N}z9";
    private FoundationTestHost host = null!;

    public async Task InitializeAsync()
    {
        host = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(mail);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
    }

    public Task DisposeAsync() => host is null ? Task.CompletedTask : host.DisposeAsync().AsTask();

    [Fact]
    public async Task RegistrationSavesOneUnconfirmedAccountAndEmailsTheOnlyLink()
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, fixture);

        var account = await GetAccountAsync(email);
        Assert.NotNull(account);
        Assert.False(account.Confirmed);
        Assert.True(account.Alias == fixture.Alias, "Signup did not preserve the alias.");
        Assert.True(account.NormalizedAlias == fixture.Alias.ToUpperInvariant(), "Signup did not normalize the alias.");
        Assert.Equal(1, mail.Attempts);
        var link = mail.DeliveredLink(0);

        using var unconfirmed = await SignInAsync(client, email);
        Assert.Equal(HttpStatusCode.OK, unconfirmed.StatusCode);
        await AssertProtectedPageRequiresLoginAsync(client);

        await ConfirmAndSignInAsync(client, email, link, account.Id);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("letters-only")]
    public async Task InvalidRegistrationDoesNotSaveOrSend(string invalidPassword)
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        using var client = host.CreateClient();
        using var response = await RegisterAsync(client, fixture, invalidPassword);
        var page = await ReadPageAsync(client, response);

        AssertPageContains(page, "must");
        Assert.True(await GetAccountAsync(email) is null, "Invalid registration created an account.");
        Assert.Equal(0, mail.Attempts);
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Fact]
    public async Task InvalidAliasDoesNotSaveOrSend()
    {
        var fixture = host.NewAccount(invalidAlias: true);
        using var client = host.CreateClient();
        using var response = await RegisterAsync(client, fixture, password);
        var page = WebUtility.HtmlDecode(await ReadPageAsync(client, response));

        AssertPageContains(page, "Use 3–24 letters, digits, or underscores, starting with a letter.");
        Assert.Equal(0, await CountMatchingAccountsAsync(fixture, fixture));
        Assert.Equal(0, mail.Attempts);
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateRegistrationKeepsTheOriginalAccount(bool claimEmail)
    {
        var fixture = host.NewAccount();
        var competing = ConflictingSignup(fixture, host.NewAccount(), claimEmail);
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, fixture);
        var original = await GetAccountAsync(fixture.Email);
        Assert.NotNull(original);

        using var duplicate = await RegisterAsync(client, competing, password);
        await AssertRegistrationConflictAsync(client, duplicate);
        var existing = await GetAccountAsync(fixture.Email);
        Assert.NotNull(existing);
        Assert.True(original == existing, "Duplicate registration changed the original account.");
        Assert.Equal(1, await CountMatchingAccountsAsync(fixture, competing));
        Assert.Equal(1, mail.Attempts);
        Assert.Equal(1, mail.DeliveredCount);
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Theory]
    [InlineData(true, "EmailIndex")]
    [InlineData(false, "UserNameIndex")]
    public async Task ConcurrentRegistrationPersistsOnlyOneClaim(bool claimEmail, string index)
    {
        var first = host.NewAccount();
        var second = ConflictingSignup(first, host.NewAccount(), claimEmail);
        using var firstClient = host.CreateClient();
        using var secondClient = host.CreateClient();
        host.SynchronizeNextTwoSignups();

        var responses = await Task.WhenAll(RegisterAsync(firstClient, first, password),
            RegisterAsync(secondClient, second, password));
        using var firstResponse = responses[0];
        using var secondResponse = responses[1];

        Assert.Equal(index, Assert.Single(host.SignupRaceConflicts));
        Assert.Equal(1, await CountMatchingAccountsAsync(first, second));
        Assert.Equal(1, mail.Attempts);
        Assert.Equal(1, mail.DeliveredCount);
        var winningId = QueryHelpers.ParseQuery(mail.DeliveredLink(0).Query)["userId"].ToString();
        var winner = await GetAccountAsync(first.Email);
        if (!claimEmail && winner is null)
        {
            winner = await GetAccountAsync(second.Email);
        }

        Assert.NotNull(winner);
        Assert.True(winner.Id == winningId, "The confirmation link was not issued for the persisted winner.");
        var firstWon = winner.Alias == first.Alias && winner.Email == first.Email;
        var secondWon = winner.Alias == second.Alias && winner.Email == second.Email;
        Assert.True(firstWon || secondWon, "The saved identifiers did not match either submission.");
        await AssertRegistrationConflictAsync(firstWon ? secondClient : firstClient,
            firstWon ? secondResponse : firstResponse);
        await AssertProtectedPageRequiresLoginAsync(firstClient);
        await AssertProtectedPageRequiresLoginAsync(secondClient);
    }

    private static AccountFixture ConflictingSignup(AccountFixture original, AccountFixture other, bool claimEmail) =>
        claimEmail ? other with { Email = original.Email.ToUpperInvariant() }
            : other with { Alias = original.Alias.ToUpperInvariant() };

    private async Task AssertRegistrationConflictAsync(HttpClient client, HttpResponseMessage response)
    {
        var page = await ReadPageAsync(client, response);
        AssertMailOnly(page);
        AssertPageContains(ReadStatus(page), "Could not register with those details.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TamperedOrExpiredConfirmationLeavesAccountUnconfirmed(bool expired)
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, fixture);
        var original = await GetAccountAsync(email);
        Assert.NotNull(original);

        var link = mail.DeliveredLink(0).PathAndQuery;
        if (expired)
        {
            // Change the test host's real Identity token lifespan after the link was issued.
            host.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
                .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        }
        else
        {
            link = QueryHelpers.AddQueryString(ConfirmPath, new Dictionary<string, string?>
            {
                ["userId"] = original.Id,
                ["code"] = WebEncoders.Base64UrlEncode("invalid-test-token"u8.ToArray())
            });
        }

        using var confirmation = await client.GetAsync(link);
        var page = await ReadPageAsync(client, confirmation);
        AssertPageContains(ReadStatus(page), "Error");
        AssertMailOnly(page);
        var unchanged = await GetAccountAsync(email);
        Assert.NotNull(unchanged);
        Assert.False(unchanged.Confirmed);
        Assert.True(original.Id == unchanged.Id, "Invalid confirmation changed the account ID.");
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Fact]
    public async Task ResendSharesSignupCooldownAndHidesAccountState()
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, fixture);

        clock.Advance(TimeSpan.FromSeconds(59));
        var cooldownStatus = await ResendAsync(client, email.ToUpperInvariant());
        Assert.Equal(1, mail.Attempts);
        var unknownStatus = await ResendAsync(client, host.NewEmailAddress());
        Assert.True(cooldownStatus == unknownStatus, "Resend disclosed account state.");
        Assert.Equal(1, mail.Attempts);

        clock.Advance(TimeSpan.FromSeconds(1));
        await ResendAsync(client, email);
        Assert.Equal(2, mail.Attempts);
        Assert.Equal(2, mail.DeliveredCount);

        using var confirmed = await client.GetAsync(mail.DeliveredLink(1).PathAndQuery);
        AssertPageContains(await ReadPageAsync(client, confirmed), "Account confirmed");
        clock.Advance(TimeSpan.FromSeconds(60));
        var confirmedStatus = await ResendAsync(client, email);
        Assert.True(cooldownStatus == confirmedStatus, "Resend disclosed confirmation state.");
        Assert.Equal(2, mail.Attempts);
    }

    [Fact]
    public async Task PostSaveMailFailureCanBeRecoveredByResend()
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        using var client = host.CreateClient();
        mail.FailNextDelivery = true;
        using var response = await RegisterAsync(client, fixture, password);
        var page = await ReadPageAsync(client, response);
        AssertMailOnly(page);
        Assert.True(Regex.IsMatch(ReadStatus(page), "(?i)(could not|couldn't|unable to|failed to) send"),
            "The saved-account response did not communicate the send failure.");
        AssertPageContains(page, "Account/ResendEmailConfirmation");
        Assert.Equal(1, mail.Attempts);
        Assert.Equal(0, mail.DeliveredCount);

        var saved = await GetAccountAsync(email);
        Assert.NotNull(saved);
        Assert.False(saved.Confirmed);

        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await ResendAsync(client, email.ToUpperInvariant());
        Assert.Equal(1, mail.Attempts);
        Assert.Equal(0, mail.DeliveredCount);

        clock.Advance(TimeSpan.FromTicks(1));
        await ResendAsync(client, email);
        Assert.Equal(2, mail.Attempts);
        Assert.Equal(1, mail.DeliveredCount);
        await ConfirmAndSignInAsync(client, email, mail.DeliveredLink(0), saved.Id);
    }

    [Fact]
    public async Task RetryAfterAnUnobservedResponseKeepsTheSavedAccount()
    {
        var fixture = host.NewAccount();
        var email = fixture.Email;
        // Model the browser losing the outcome after the server handled the first POST.
        using (var firstClient = host.CreateClient())
        using (await RegisterAsync(firstClient, fixture, password))
        {
        }

        var saved = await GetAccountAsync(email);
        Assert.NotNull(saved);
        Assert.False(saved.Confirmed);
        Assert.Equal(1, mail.Attempts);

        using var retryClient = host.CreateClient();
        using var retry = await RegisterAsync(retryClient, fixture, password);
        AssertMailOnly(await ReadPageAsync(retryClient, retry));
        var existing = await GetAccountAsync(email);
        Assert.NotNull(existing);
        Assert.True(saved.Id == existing.Id, "Registration retry replaced the saved account.");
        Assert.Equal(1, mail.Attempts);

        clock.Advance(TimeSpan.FromSeconds(60));
        await ResendAsync(retryClient, email);
        Assert.Equal(2, mail.Attempts);
        await ConfirmAndSignInAsync(retryClient, email, mail.DeliveredLink(1), saved.Id);
    }

    [Fact]
    public async Task VerifiedEmailChangePreservesIdentityAndMovesSignInAndRecovery()
    {
        const string managePath = "/Account/Manage/Email";
        const string confirmHandler = "confirm-email-change";
        const string invalid = "This email change link is invalid or expired.";
        var owner = host.NewAccount();
        var other = host.NewAccount();
        var destination = host.NewEmailAddress();
        using var ownerClient = host.CreateClient();
        using var otherClient = host.CreateClient();
        var before = await RegisterConfirmAndSignInAsync(ownerClient, owner);
        var otherBefore = await RegisterConfirmAndSignInAsync(otherClient, other);

        using var request = await PostFormAsync(ownerClient, managePath, "change-email",
            new() { ["Input.NewEmail"] = destination });
        var requestPage = await ReadPageAsync(ownerClient, request);
        AssertPageContains(requestPage, "Confirmation link to change email sent.");
        AssertMailOnly(requestPage);
        var changeLink = mail.ChangeLink;
        Assert.True(mail.ChangeRecipient == destination, "The change link was not delivered to the proposed address.");

        using var opening = await ownerClient.GetAsync(changeLink.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, opening.StatusCode);
        Assert.True(before == await GetAccountAsync(owner.Email), "Opening the link changed the current account.");
        Assert.Null(await GetAccountAsync(destination));
        using (var beforeConfirmation = host.CreateClient())
        {
            using var oldLogin = await SignInAsync(beforeConfirmation, owner.Email);
            Assert.Equal(HttpStatusCode.Redirect, oldLogin.StatusCode);
        }

        using var wrongAccount = await otherClient.GetAsync(changeLink.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, wrongAccount.StatusCode);
        AssertPageContains(await wrongAccount.Content.ReadAsStringAsync(), invalid);
        using var wrongPost = await SendFormAsync(otherClient, changeLink.PathAndQuery,
            new() { ["_handler"] = confirmHandler });
        if (wrongPost.StatusCode != HttpStatusCode.BadRequest)
        {
            Assert.Equal(HttpStatusCode.OK, wrongPost.StatusCode);
            AssertPageContains(await wrongPost.Content.ReadAsStringAsync(), invalid);
        }

        var invalidPath = QueryHelpers.AddQueryString(changeLink.AbsolutePath, new Dictionary<string, string?>
        {
            ["userId"] = before.Id,
            ["email"] = destination,
            ["code"] = WebEncoders.Base64UrlEncode("invalid-test-token"u8.ToArray()),
        });
        using var invalidPost = await PostFormAsync(ownerClient, invalidPath, confirmHandler, new());
        Assert.Equal(HttpStatusCode.OK, invalidPost.StatusCode);
        AssertPageContains(await invalidPost.Content.ReadAsStringAsync(), invalid);
        Assert.True(before == await GetAccountAsync(owner.Email), "A rejected change updated the original account.");
        Assert.True(otherBefore == await GetAccountAsync(other.Email), "A rejected change updated a different account.");
        Assert.Null(await GetAccountAsync(destination));

        using var validPost = await PostFormAsync(ownerClient, changeLink.PathAndQuery, confirmHandler, new());
        Assert.Equal(HttpStatusCode.OK, validPost.StatusCode);
        AssertPageContains(await validPost.Content.ReadAsStringAsync(), "Your email has been changed.");
        var expected = before with { Email = destination, NormalizedEmail = destination.ToUpperInvariant() };
        Assert.True(expected == await GetAccountAsync(destination), "The verified change did not preserve the expected Identity fields.");
        Assert.Null(await GetAccountAsync(owner.Email));

        using var replay = await PostFormAsync(ownerClient, changeLink.PathAndQuery, confirmHandler, new());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        AssertPageContains(await replay.Content.ReadAsStringAsync(), invalid);
        Assert.True(expected == await GetAccountAsync(destination), "Replaying the link changed the account.");

        using var fresh = host.CreateClient();
        using var oldAddress = await SignInAsync(fresh, owner.Email);
        Assert.Equal(HttpStatusCode.OK, oldAddress.StatusCode);
        await AssertProtectedPageRequiresLoginAsync(fresh);
        using var newAddress = await SignInAsync(fresh, destination);
        Assert.Equal(HttpStatusCode.Redirect, newAddress.StatusCode);
        using var protectedPage = await fresh.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, protectedPage.StatusCode);

        var oldFeedback = await RequestPasswordResetAsync(fresh, owner.Email);
        Assert.Equal(0, mail.ResetDeliveries);
        var newFeedback = await RequestPasswordResetAsync(fresh, destination);
        Assert.True(oldFeedback == newFeedback, "Password recovery disclosed whether the address was current.");
        Assert.Equal(1, mail.ResetDeliveries);
        Assert.True(mail.ResetRecipient == destination, "Password recovery did not use the new address.");
    }

    [Fact]
    public async Task PersistedPasskeyOptionsBindToTheAccountEmailOrAllowDiscovery()
    {
        var owner = host.NewAccount();
        var other = host.NewAccount();
        using var ownerClient = host.CreateClient();
        using var otherClient = host.CreateClient();
        var ownerAccount = await RegisterConfirmAndSignInAsync(ownerClient, owner);
        var otherAccount = await RegisterConfirmAndSignInAsync(otherClient, other);
        var credentialId = Guid.NewGuid().ToByteArray();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(ownerAccount.Id);
            Assert.NotNull(user);
            var passkey = new UserPasskeyInfo(credentialId, [1], DateTimeOffset.UtcNow, 0,
                ["internal"], true, false, false, [], []);
            Assert.True((await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded,
                "Could not seed the synthetic passkey through the real Identity store.");
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var reloaded = await users.FindByIdAsync(ownerAccount.Id);
            Assert.NotNull(reloaded);
            var persisted = Assert.Single(await users.GetPasskeysAsync(reloaded));
            Assert.True(credentialId.SequenceEqual(persisted.CredentialId), "The passkey did not round-trip.");
            var unrelated = await users.FindByIdAsync(otherAccount.Id);
            Assert.NotNull(unrelated);
            Assert.Empty(await users.GetPasskeysAsync(unrelated));
        }

        using var anonymous = host.CreateClient();
        var directed = await RequestPasskeyOptionsAsync(anonymous, owner.Email.ToUpperInvariant());
        var unrelatedOptions = await RequestPasskeyOptionsAsync(anonymous, other.Email);
        var discoverable = await RequestPasskeyOptionsAsync(anonymous, "");
        var encodedCredential = Base64Url.EncodeToString(credentialId);
        Assert.Contains(encodedCredential, directed.Credentials);
        Assert.True(directed.SubjectId == ownerAccount.Id, "The directed challenge did not bind to the owner.");
        Assert.DoesNotContain(encodedCredential, unrelatedOptions.Credentials);
        Assert.True(unrelatedOptions.SubjectId == otherAccount.Id, "The other address did not bind to its own account.");
        Assert.Empty(discoverable.Credentials);
        Assert.Null(discoverable.SubjectId);
    }

    private async Task<AccountState> RegisterConfirmAndSignInAsync(HttpClient client, AccountFixture fixture)
    {
        var deliveryIndex = mail.DeliveredCount;
        await RegisterSuccessfullyAsync(client, fixture);
        var account = await GetAccountAsync(fixture.Email);
        Assert.NotNull(account);
        await ConfirmAndSignInAsync(client, fixture.Email, mail.DeliveredLink(deliveryIndex), account.Id);
        return account with { Confirmed = true };
    }

    private async Task<string> RequestPasswordResetAsync(HttpClient client, string email)
    {
        using var response = await PostFormAsync(client, "/Account/ForgotPassword", "forgot-password",
            new() { ["Input.Email"] = email });
        var page = await ReadPageAsync(client, response);
        AssertMailOnly(page);
        return ReadStatus(page);
    }

    private async Task<(string[] Credentials, string? SubjectId)> RequestPasskeyOptionsAsync(HttpClient client, string email)
    {
        using var response = await SendFormAsync(client, "/Account/PasskeyRequestOptions", new() { ["email"] = email });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var options = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var allowed = options.RootElement.GetProperty("allowCredentials").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!).ToArray();

        var cookieOptions = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.TwoFactorUserIdScheme);
        var cookies = response.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value));
        var stateCookie = Assert.Single(cookies, cookie => cookie.Name.Value == cookieOptions.Cookie.Name);
        var ticket = cookieOptions.TicketDataFormat.Unprotect(stateCookie.Value.Value);
        Assert.NotNull(ticket);
        using var state = JsonDocument.Parse(ticket.Properties.Items["PasskeyState"]!);
        return (allowed, state.RootElement.TryGetProperty("userId", out var value) ? value.GetString() : null);
    }

    private async Task<AccountState?> GetAccountAsync(string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByEmailAsync(email);
        return user is null ? null : new(user.Id, user.Email, user.UserName, user.NormalizedUserName,
            user.NormalizedEmail, user.EmailConfirmed);
    }

    private async Task<int> CountMatchingAccountsAsync(AccountFixture first, AccountFixture second)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var emails = new[] { users.NormalizeEmail(first.Email), users.NormalizeEmail(second.Email) };
        var aliases = new[] { users.NormalizeName(first.Alias), users.NormalizeName(second.Alias) };
        return await users.Users.CountAsync(user =>
            emails.Contains(user.NormalizedEmail) || aliases.Contains(user.NormalizedUserName));
    }

    private async Task RegisterSuccessfullyAsync(HttpClient client, AccountFixture fixture)
    {
        using var response = await RegisterAsync(client, fixture, password);
        var page = await ReadPageAsync(client, response);
        AssertPageContains(page, "check your email");
        AssertMailOnly(page);
    }

    private Task<HttpResponseMessage> RegisterAsync(HttpClient client, AccountFixture fixture, string suppliedPassword)
    {
        host.TrackSignup(fixture);
        return PostFormAsync(client, RegisterPath, "register", new()
        {
            ["Input.Email"] = fixture.Email,
            ["Input.UserName"] = fixture.Alias,
            ["Input.Password"] = suppliedPassword,
            ["Input.ConfirmPassword"] = suppliedPassword
        });
    }

    private Task<HttpResponseMessage> SignInAsync(HttpClient client, string email) =>
        PostFormAsync(client, LoginPath, "login", new()
        {
            ["Input.Email"] = email,
            ["Input.Password"] = password
        });

    private async Task<string> ResendAsync(HttpClient client, string email)
    {
        using var response = await PostFormAsync(client, ResendPath, "resend-email-confirmation", new()
        {
            ["Input.Email"] = email
        });
        var page = await ReadPageAsync(client, response);
        AssertMailOnly(page);
        return ReadStatus(page);
    }

    private async Task ConfirmAndSignInAsync(HttpClient client, string email, Uri link, string expectedId)
    {
        using var confirmation = await client.GetAsync(link.PathAndQuery);
        AssertPageContains(await ReadPageAsync(client, confirmation), "Account confirmed");

        using var signIn = await SignInAsync(client, email);
        Assert.True((int)signIn.StatusCode is >= 300 and < 400, "Confirmed sign-in did not redirect.");
        using var protectedPage = await client.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, protectedPage.StatusCode);

        var account = await GetAccountAsync(email);
        Assert.NotNull(account);
        Assert.True(account.Confirmed);
        Assert.True(expectedId == account.Id, "Confirmation or sign-in changed the account ID.");
    }

    private static async Task AssertProtectedPageRequiresLoginAsync(HttpClient client)
    {
        using var page = await client.GetAsync("/auth");
        Assert.True((int)page.StatusCode is >= 300 and < 400, "Anonymous access did not redirect.");
        Assert.True(page.Headers.Location?.OriginalString.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase) == true,
            "Anonymous access did not redirect to login.");
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string path, string handler, Dictionary<string, string> fields)
    {
        using var get = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var html = await get.Content.ReadAsStringAsync();
        var form = Regex.Matches(html, @"<form\b[^>]*>(.*?)</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
            .Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .SingleOrDefault(contents => ReadInput(contents, "_handler") == handler);
        Assert.True(form is not null, "The expected account form was not rendered.");
        fields.Add("_handler", handler);
        // .NET 11 SSR renders a token only if token-based antiforgery middleware is enabled.
        if (ReadInput(form!, "__RequestVerificationToken") is { Length: > 0 } token)
        {
            fields.Add("__RequestVerificationToken", token);
        }

        return await SendFormAsync(client, path, fields);
    }

    private static async Task<HttpResponseMessage> SendFormAsync(
        HttpClient client, string path, Dictionary<string, string> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private static string? ReadInput(string form, string field)
    {
        foreach (Match input in Regex.Matches(form, @"<input\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var name = Regex.Match(input.Value, @"\bname=""([^""]*)""", RegexOptions.IgnoreCase);
            if (name.Groups[1].Value == field)
            {
                var value = Regex.Match(input.Value, @"\bvalue=""([^""]*)""", RegexOptions.IgnoreCase);
                return WebUtility.HtmlDecode(value.Groups[1].Value);
            }
        }

        return null;
    }

    private async Task<string> ReadPageAsync(HttpClient client, HttpResponseMessage response)
    {
        var originalBody = await response.Content.ReadAsStringAsync();
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            AssertMailOnly(originalBody);
            Assert.NotNull(response.Headers.Location);
            var location = new Uri(client.BaseAddress!, response.Headers.Location);
            Assert.True(location.Scheme == "https" && location.Host == "localhost", "Unexpected account redirect origin.");
            AssertMailOnly(location.PathAndQuery);
            using var redirected = await client.GetAsync(location.PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, redirected.StatusCode);
            return await redirected.Content.ReadAsStringAsync();
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return originalBody;
    }

    private static string ReadStatus(string page)
    {
        var status = Regex.Match(page, """<div\b[^>]*class="alert [^"]*"[^>]*>(.*?)</div>""",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!status.Success)
        {
            status = Regex.Match(page, """<p\b[^>]*role="alert"[^>]*>(.*?)</p>""",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
        }
        Assert.True(status.Success, "The account page did not show status feedback.");
        return WebUtility.HtmlDecode(Regex.Replace(status.Groups[1].Value, "<[^>]*>", "")).Trim();
    }

    private static void AssertPageContains(string page, string expected) =>
        Assert.True(page.Contains(expected, StringComparison.OrdinalIgnoreCase), $"Expected account feedback containing '{expected}'.");

    private void AssertMailOnly(string text)
    {
        var decoded = WebUtility.UrlDecode(WebUtility.HtmlDecode(text));
        Assert.False(decoded.Contains($"{ConfirmPath}?", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("/Account/ConfirmEmailChange?", StringComparison.OrdinalIgnoreCase)
            || decoded.Contains("/Account/ResetPassword?", StringComparison.OrdinalIgnoreCase)
            || mail.ContainsConfirmationCode(decoded), "The account response exposed an emailed link or code.");
    }

    private sealed record AccountState(string Id, string? Email, string? Alias, string? NormalizedAlias,
        string? NormalizedEmail, bool Confirmed);

    private sealed class CaptureEmailSender : IEmailSender<ApplicationUser>
    {
        private readonly Lock captureLock = new();
        private readonly List<Uri> links = [];
        private readonly List<string> attemptedCodes = [];
        private Uri? changeLink;

        public bool FailNextDelivery { get; set; }
        public int Attempts { get; private set; }
        public int DeliveredCount => links.Count;
        public Uri ChangeLink => changeLink ?? throw new InvalidOperationException("No email change link was captured.");
        public string? ChangeRecipient { get; private set; }
        public int ResetDeliveries { get; private set; }
        public string? ResetRecipient { get; private set; }

        public bool ContainsConfirmationCode(string text)
        {
            lock (captureLock)
            {
                return attemptedCodes.Any(code => text.Contains(code, StringComparison.Ordinal));
            }
        }

        public Uri DeliveredLink(int index)
        {
            Assert.True(index < links.Count, "The expected private confirmation email was not captured.");
            return links[index];
        }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            var link = ParseLink(confirmationLink);
            lock (captureLock)
            {
                RememberCode(link);
                if (link.AbsolutePath == "/Account/ConfirmEmailChange")
                {
                    changeLink = link;
                    ChangeRecipient = email;
                    return Task.CompletedTask;
                }

                Assert.True(link.AbsolutePath == ConfirmPath, "Unexpected confirmation link path.");
                Attempts++;
                if (FailNextDelivery)
                {
                    FailNextDelivery = false;
                    throw new InvalidOperationException("Simulated confirmation delivery failure.");
                }

                links.Add(link);
                return Task.CompletedTask;
            }
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink)
        {
            var link = ParseLink(resetLink);
            Assert.True(link.AbsolutePath == "/Account/ResetPassword", "Unexpected recovery link path.");
            lock (captureLock)
            {
                RememberCode(link);
                ResetDeliveries++;
                ResetRecipient = email;
            }
            return Task.CompletedTask;
        }

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
            throw new InvalidOperationException("Unexpected password reset code during an account-flow test.");

        private static Uri ParseLink(string text)
        {
            Assert.True(Uri.TryCreate(WebUtility.HtmlDecode(text), UriKind.Absolute, out var link)
                && link.Scheme == "https" && link.Host == "localhost",
                "The email did not contain a valid local link.");
            return link!;
        }

        private void RememberCode(Uri link)
        {
            var code = QueryHelpers.ParseQuery(link.Query)["code"].ToString();
            Assert.True(code.Length > 0, "The email did not contain its expected code.");
            attemptedCodes.Add(code);
        }
    }
}
