using System.Net;
using System.Text.RegularExpressions;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class AccountFlowTests : IAsyncLifetime
{
    private const string RegisterPath = "/Account/Register";
    private const string ResendPath = "/Account/ResendEmailConfirmation";
    private const string LoginPath = "/Account/Login?returnUrl=%2Fauth";
    private const string ConfirmPath = "/Account/ConfirmEmail";

    private readonly CaptureEmailSender mail = new();
    private readonly TestClock clock = new();
    private readonly List<string> fixtureEmails = [];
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

    public async Task DisposeAsync()
    {
        if (host is null)
        {
            return;
        }

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var approvedNames = fixtureEmails.Select(users.NormalizeName).ToArray();
            var fixtureIds = await users.Users
                .Where(user => user.NormalizedUserName != null && approvedNames.Contains(user.NormalizedUserName))
                .Select(user => user.Id)
                .ToArrayAsync();

            foreach (var id in fixtureIds)
            {
                var user = await users.FindByIdAsync(id);
                if (user is not null && approvedNames.Contains(user.NormalizedUserName))
                {
                    var result = await users.DeleteAsync(user);
                    Assert.True(result.Succeeded, "Could not clean up a synthetic account.");
                }
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task RegistrationSavesOneUnconfirmedAccountAndEmailsTheOnlyLink()
    {
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, email);

        var account = await GetAccountAsync(email);
        Assert.NotNull(account);
        Assert.False(account.Confirmed);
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
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        using var response = await RegisterAsync(client, email, invalidPassword);
        var page = await ReadPageAsync(client, response);

        AssertPageContains(page, "must");
        Assert.True(await GetAccountAsync(email) is null, "Invalid registration created an account.");
        Assert.Equal(0, mail.Attempts);
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Fact]
    public async Task DuplicateRegistrationKeepsTheOriginalAccount()
    {
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, email);
        var original = await GetAccountAsync(email);
        Assert.NotNull(original);

        using var duplicate = await RegisterAsync(client, email.ToUpperInvariant(), password);
        var page = await ReadPageAsync(client, duplicate);
        AssertMailOnly(page);
        Assert.True(!string.IsNullOrWhiteSpace(ReadStatus(page)), "Duplicate registration showed no feedback.");
        var existing = await GetAccountAsync(email);
        Assert.NotNull(existing);
        Assert.True(original.Id == existing.Id, "Duplicate registration changed the account ID.");
        Assert.False(existing.Confirmed);
        Assert.Equal(1, mail.Attempts);
        await AssertProtectedPageRequiresLoginAsync(client);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TamperedOrExpiredConfirmationLeavesAccountUnconfirmed(bool expired)
    {
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, email);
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
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        await RegisterSuccessfullyAsync(client, email);

        clock.Advance(TimeSpan.FromSeconds(59));
        var cooldownStatus = await ResendAsync(client, email.ToUpperInvariant());
        Assert.Equal(1, mail.Attempts);
        var unknownStatus = await ResendAsync(client, NewFixtureEmail());
        Assert.True(cooldownStatus == unknownStatus, "Resend disclosed account state.");
        Assert.Equal(1, mail.Attempts);

        clock.Advance(TimeSpan.FromSeconds(1));
        await ResendAsync(client, email);
        Assert.Equal(2, mail.Attempts);
        Assert.Equal(2, mail.DeliveredCount);

        using var confirmed = await client.GetAsync(mail.DeliveredLink(1).PathAndQuery);
        AssertPageContains(await ReadPageAsync(client, confirmed), "Thank you for confirming");
        clock.Advance(TimeSpan.FromSeconds(60));
        var confirmedStatus = await ResendAsync(client, email);
        Assert.True(cooldownStatus == confirmedStatus, "Resend disclosed confirmation state.");
        Assert.Equal(2, mail.Attempts);
    }

    [Fact]
    public async Task PostSaveMailFailureCanBeRecoveredByResend()
    {
        var email = NewFixtureEmail();
        using var client = host.CreateClient();
        mail.FailNextDelivery = true;
        using var response = await RegisterAsync(client, email, password);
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

        clock.Advance(TimeSpan.FromSeconds(60));
        await ResendAsync(client, email);
        Assert.Equal(2, mail.Attempts);
        Assert.Equal(1, mail.DeliveredCount);
        await ConfirmAndSignInAsync(client, email, mail.DeliveredLink(0), saved.Id);
    }

    [Fact]
    public async Task RetryAfterAnUnobservedResponseKeepsTheSavedAccount()
    {
        var email = NewFixtureEmail();
        // Model the browser losing the outcome after the server handled the first POST.
        using (var firstClient = host.CreateClient())
        using (await RegisterAsync(firstClient, email, password))
        {
        }

        var saved = await GetAccountAsync(email);
        Assert.NotNull(saved);
        Assert.False(saved.Confirmed);
        Assert.Equal(1, mail.Attempts);

        using var retryClient = host.CreateClient();
        using var retry = await RegisterAsync(retryClient, email, password);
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

    private string NewFixtureEmail()
    {
        var email = host.NewEmailAddress();
        fixtureEmails.Add(email);
        return email;
    }

    private async Task<AccountState?> GetAccountAsync(string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var normalizedName = users.NormalizeName(email);
        return await users.Users.AsNoTracking()
            .Where(user => user.NormalizedUserName == normalizedName)
            .Select(user => new AccountState(user.Id, user.EmailConfirmed))
            .SingleOrDefaultAsync();
    }

    private async Task RegisterSuccessfullyAsync(HttpClient client, string email)
    {
        using var response = await RegisterAsync(client, email, password);
        var page = await ReadPageAsync(client, response);
        AssertPageContains(page, "check your email");
        AssertMailOnly(page);
    }

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string email, string suppliedPassword) =>
        PostFormAsync(client, RegisterPath, "register", new()
        {
            ["Input.Email"] = email,
            ["Input.Password"] = suppliedPassword,
            ["Input.ConfirmPassword"] = suppliedPassword
        });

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
        AssertPageContains(await ReadPageAsync(client, confirmation), "Thank you for confirming");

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
        Assert.False(decoded.Contains($"{ConfirmPath}?", StringComparison.OrdinalIgnoreCase) ||
            mail.ContainsConfirmationCode(decoded), "The account response exposed a confirmation link or code.");
    }

    private sealed record AccountState(string Id, bool Confirmed);

    private sealed class CaptureEmailSender : IEmailSender<ApplicationUser>
    {
        private readonly List<Uri> links = [];
        private readonly List<string> attemptedCodes = [];

        public bool FailNextDelivery { get; set; }
        public int Attempts => attemptedCodes.Count;
        public int DeliveredCount => links.Count;

        public bool ContainsConfirmationCode(string text) =>
            attemptedCodes.Any(code => text.Contains(code, StringComparison.Ordinal));

        public Uri DeliveredLink(int index)
        {
            Assert.True(index < links.Count, "The expected private confirmation email was not captured.");
            return links[index];
        }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            var decoded = WebUtility.HtmlDecode(confirmationLink);
            Assert.True(Uri.TryCreate(decoded, UriKind.Absolute, out var link)
                && link.Scheme == "https" && link.Host == "localhost" && link.AbsolutePath == ConfirmPath,
                "The email did not contain a valid confirmation link.");
            var code = QueryHelpers.ParseQuery(link!.Query)["code"].ToString();
            Assert.True(code.Length > 0, "The email did not contain a confirmation code.");
            attemptedCodes.Add(code);

            if (FailNextDelivery)
            {
                FailNextDelivery = false;
                throw new InvalidOperationException("Could not send mail to local Mailpit.");
            }

            links.Add(link);
            return Task.CompletedTask;
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
            throw new InvalidOperationException("Unexpected password reset during an account-flow test.");

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
            throw new InvalidOperationException("Unexpected password reset during an account-flow test.");
    }
}
