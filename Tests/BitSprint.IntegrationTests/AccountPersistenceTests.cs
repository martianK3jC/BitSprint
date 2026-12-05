using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Xunit;
using AccountFixture = BitSprint.IntegrationTests.FoundationTestHost.AccountFixture;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class AccountPersistenceTests : IAsyncLifetime
{
    private const string RegisterPath = "/Account/Register";
    private const string LoginPath = "/Account/Login?returnUrl=%2Fauth";
    private const string ResendPath = "/Account/ResendEmailConfirmation";

    private readonly CaptureEmailSender mail = new();
    private readonly string password = $"P!{Guid.NewGuid():N}z9";
    private FoundationTestHost host = null!;

    public async Task InitializeAsync()
    {
        host = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(mail);
        });
    }

    public Task DisposeAsync() => host is null ? Task.CompletedTask : host.DisposeAsync().AsTask();

    [Fact]
    public async Task ConfirmedAccountsAndVerifiedEmailChangeSurviveHostRestartWithVerifiedPasswordHashes()
    {
        var first = host.NewAccount();
        var second = host.NewAccount();
        var updatedEmail = host.NewEmailAddress();

        using var firstClient = host.CreateClient();
        using var secondClient = host.CreateClient();

        var firstBefore = await RegisterConfirmAndSignInAsync(firstClient, first);
        var secondBefore = await RegisterConfirmAndSignInAsync(secondClient, second);

        // Perform a verified email change on the first account before simulated restart.
        using var changeRequest = await PostFormAsync(firstClient, "/Account/Manage/Email", "change-email",
            new() { ["Input.NewEmail"] = updatedEmail });
        Assert.Equal(HttpStatusCode.OK, changeRequest.StatusCode);
        Assert.Contains("Confirmation link to change email sent.", await changeRequest.Content.ReadAsStringAsync());

        var changeLink = mail.LastChangeLink;
        Assert.NotNull(changeLink);
        using var confirmChange = await PostFormAsync(firstClient, changeLink.PathAndQuery, "confirm-email-change", new());
        Assert.Equal(HttpStatusCode.OK, confirmChange.StatusCode);
        Assert.Contains("Your email has been changed.", await confirmChange.Content.ReadAsStringAsync());

        // SC-004 storage checks: verified password hashes and known synthetic fixture inventory.
        await AssertStoredPasswordHashVerifiedAsync(host.Services, firstBefore.Id, password);
        await AssertStoredPasswordHashVerifiedAsync(host.Services, secondBefore.Id, password);
        await AssertKnownSyntheticFixtureInventoryAsync(host.Services, [firstBefore.Id, secondBefore.Id]);

        // Simulate an application restart with a fresh host, NpgsqlDataSource, and fresh browser clients.
        await using var restartedHost = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(new CaptureEmailSender());
        });

        using var restartedFirst = restartedHost.CreateClient();
        using var oldAddressLogin = await SignInAsync(restartedFirst, first.Email);
        Assert.Equal(HttpStatusCode.OK, oldAddressLogin.StatusCode);
        Assert.False(HasApplicationCookie(restartedHost.Services, oldAddressLogin));

        using var newAddressLogin = await SignInAsync(restartedFirst, updatedEmail);
        Assert.Equal(HttpStatusCode.Redirect, newAddressLogin.StatusCode);
        Assert.True(HasApplicationCookie(restartedHost.Services, newAddressLogin));
        using var firstProtected = await restartedFirst.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, firstProtected.StatusCode);
        Assert.Contains(first.Alias, await firstProtected.Content.ReadAsStringAsync());

        using var restartedSecond = restartedHost.CreateClient();
        using var secondLogin = await SignInAsync(restartedSecond, second.Email);
        Assert.Equal(HttpStatusCode.Redirect, secondLogin.StatusCode);
        Assert.True(HasApplicationCookie(restartedHost.Services, secondLogin));
        using var secondProtected = await restartedSecond.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, secondProtected.StatusCode);
        Assert.Contains(second.Alias, await secondProtected.Content.ReadAsStringAsync());

        var expectedFirst = firstBefore with { Email = updatedEmail, NormalizedEmail = updatedEmail.ToUpperInvariant() };
        var firstAfter = await GetAccountByIdAsync(restartedHost.Services, firstBefore.Id);
        var secondAfter = await GetAccountByIdAsync(restartedHost.Services, secondBefore.Id);
        Assert.True(expectedFirst == firstAfter, "Restarted first account did not preserve expected ID, alias, confirmation, or updated email.");
        Assert.True(secondBefore == secondAfter, "Restarted second account did not preserve expected ID, alias, confirmation, or email.");

        await AssertStoredPasswordHashVerifiedAsync(restartedHost.Services, firstBefore.Id, password);
        await AssertStoredPasswordHashVerifiedAsync(restartedHost.Services, secondBefore.Id, password);
        await AssertKnownSyntheticFixtureInventoryAsync(restartedHost.Services, [firstBefore.Id, secondBefore.Id]);
    }

    [Fact]
    public async Task StorageOutageFailsSafelyWithoutSessionsFalseSuccessOrSqliteFallbackAndRecovers()
    {
        var confirmed = host.NewAccount();
        var unconfirmed = host.NewAccount();
        var outageSignup = host.NewAccount();
        var unknownResendEmail = host.NewEmailAddress();

        using var setupClient = host.CreateClient();
        var confirmedState = await RegisterConfirmAndSignInAsync(setupClient, confirmed);

        using var unconfirmedClient = host.CreateClient();
        var linkIndex = mail.ConfirmationLinks.Count;
        await RegisterAsync(unconfirmedClient, unconfirmed);
        var unconfirmedBefore = await GetAccountByEmailAsync(host.Services, unconfirmed.Email);
        Assert.NotNull(unconfirmedBefore);
        Assert.False(unconfirmedBefore.Confirmed);
        var pendingConfirmLink = mail.ConfirmationLinks[linkIndex];

        var sqlitePath = ResolveLegacySqlitePath();
        var sqliteHashBefore = await ComputeFileSha256Async(sqlitePath);

        var outageMail = new CaptureEmailSender();
        await host.WithStorageUnavailableAsync(async (outageClient, outageServices) =>
        {
            // 1. Outage registration: safe retry, danger alert, no false success, no cookie, no mail.
            using var failedSignup = await PostFormAsync(outageClient, RegisterPath, "register", new()
            {
                ["Input.Email"] = outageSignup.Email,
                ["Input.UserName"] = outageSignup.Alias,
                ["Input.Password"] = password,
                ["Input.ConfirmPassword"] = password,
            });
            Assert.Equal(HttpStatusCode.OK, failedSignup.StatusCode);
            var signupHtml = WebUtility.HtmlDecode(await failedSignup.Content.ReadAsStringAsync());
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", signupHtml);
            Assert.Contains("couldn't confirm that registration went through", signupHtml);
            Assert.DoesNotContain("Confirmation link sent.", signupHtml);
            AssertSanitizedHtml(signupHtml);
            Assert.False(HasApplicationCookie(outageServices, failedSignup));

            // 2. Outage sign-in: safe retry, danger alert, no authenticated session.
            using var failedLogin = await SignInAsync(outageClient, confirmed.Email);
            Assert.Equal(HttpStatusCode.OK, failedLogin.StatusCode);
            var loginHtml = WebUtility.HtmlDecode(await failedLogin.Content.ReadAsStringAsync());
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", loginHtml);
            Assert.Contains("Could not sign in right now. Please try again later.", loginHtml);
            AssertSanitizedHtml(loginHtml);
            Assert.False(HasApplicationCookie(outageServices, failedLogin));
            using var deniedProtected = await outageClient.GetAsync("/auth");
            Assert.Equal(HttpStatusCode.Redirect, deniedProtected.StatusCode);
            Assert.True(deniedProtected.Headers.Location?.OriginalString.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase) == true,
                "Expected /auth redirect to target /Account/Login during storage outage.");

            // 3. Outage email confirmation: safe retry, danger alert, no false confirmation.
            using var failedConfirm = await outageClient.GetAsync(pendingConfirmLink.PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, failedConfirm.StatusCode);
            var confirmHtml = WebUtility.HtmlDecode(await failedConfirm.Content.ReadAsStringAsync());
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", confirmHtml);
            Assert.Contains("Could not confirm your email right now. Please try again later.", confirmHtml);
            Assert.DoesNotContain("Account confirmed", confirmHtml);
            Assert.DoesNotContain("close this tab", confirmHtml);
            AssertSanitizedHtml(confirmHtml);

            // 4. Outage resend: existing and unknown synthetic addresses get the exact same retry response and zero mail.
            using var existingResend = await PostFormAsync(outageClient, ResendPath, "resend-email-confirmation",
                new() { ["Input.Email"] = unconfirmed.Email });
            using var unknownResend = await PostFormAsync(outageClient, ResendPath, "resend-email-confirmation",
                new() { ["Input.Email"] = unknownResendEmail });
            Assert.Equal(HttpStatusCode.OK, existingResend.StatusCode);
            Assert.Equal(HttpStatusCode.OK, unknownResend.StatusCode);

            var existingHtml = WebUtility.HtmlDecode(await existingResend.Content.ReadAsStringAsync());
            var unknownHtml = WebUtility.HtmlDecode(await unknownResend.Content.ReadAsStringAsync());
            var existingAlert = ExtractStatusAlert(existingHtml);
            var unknownAlert = ExtractStatusAlert(unknownHtml);
            Assert.Equal(existingAlert, unknownAlert);
            Assert.Contains("Could not request a confirmation link right now. Please try again later.", existingAlert);
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", existingHtml);
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", unknownHtml);
            Assert.DoesNotContain("data-start-cooldown", existingHtml);
            Assert.DoesNotContain("data-start-cooldown", unknownHtml);
            AssertSanitizedHtml(existingHtml);
            AssertSanitizedHtml(unknownHtml);
            Assert.Equal(0, outageMail.Attempts);
        }, configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(outageMail);
        });

        // No SQLite fallback occurred and the outage signup did not persist in PostgreSQL.
        var sqliteHashAfter = await ComputeFileSha256Async(sqlitePath);
        Assert.Equal(sqliteHashBefore, sqliteHashAfter);
        Assert.Null(await GetAccountByEmailAsync(host.Services, outageSignup.Email));

        // Recovery: once PostgreSQL is available again, pending confirmation and fresh sign-ins succeed.
        using var recoveredClient = host.CreateClient();
        using var confirmRecovered = await recoveredClient.GetAsync(pendingConfirmLink.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirmRecovered.StatusCode);
        Assert.Contains("Account confirmed", await confirmRecovered.Content.ReadAsStringAsync());

        using var confirmedLogin = await SignInAsync(recoveredClient, confirmed.Email);
        Assert.Equal(HttpStatusCode.Redirect, confirmedLogin.StatusCode);
        Assert.True(HasApplicationCookie(host.Services, confirmedLogin));
        using var confirmedAuth = await recoveredClient.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, confirmedAuth.StatusCode);
        Assert.Contains(confirmed.Alias, await confirmedAuth.Content.ReadAsStringAsync());

        using var secondRecoveredClient = host.CreateClient();
        using var unconfirmedLogin = await SignInAsync(secondRecoveredClient, unconfirmed.Email);
        Assert.Equal(HttpStatusCode.Redirect, unconfirmedLogin.StatusCode);
        Assert.True(HasApplicationCookie(host.Services, unconfirmedLogin));
        var expectedUnconfirmed = unconfirmedBefore with { Confirmed = true };
        var unconfirmedAfter = await GetAccountByIdAsync(host.Services, unconfirmedBefore.Id);
        Assert.True(expectedUnconfirmed == unconfirmedAfter,
            "Recovered account did not preserve expected ID, alias, email, and confirmed state.");

        await AssertStoredPasswordHashVerifiedAsync(host.Services, confirmedState.Id, password);
        await AssertStoredPasswordHashVerifiedAsync(host.Services, unconfirmedBefore.Id, password);
        await AssertKnownSyntheticFixtureInventoryAsync(host.Services, [confirmedState.Id, unconfirmedBefore.Id]);
    }

    internal static StorageInventoryResult EvaluateStorageInventory(
        IReadOnlyCollection<string> persistedUserIds,
        IReadOnlyCollection<string> persistedPasskeyUserIds,
        IReadOnlyCollection<string> runFixtureIds,
        IReadOnlyCollection<string> knownTargetFixtureIds)
    {
        var persistedUsers = persistedUserIds.ToHashSet(StringComparer.Ordinal);
        var allowedUsers = runFixtureIds.Concat(knownTargetFixtureIds).ToHashSet(StringComparer.Ordinal);
        var missingRunUsers = runFixtureIds.Count(id => !persistedUsers.Contains(id));
        var unexpectedUsers = persistedUserIds.Count(id => !allowedUsers.Contains(id));
        var unexpectedPasskeys = persistedPasskeyUserIds.Count(userId => !allowedUsers.Contains(userId));
        return new(persistedUserIds.Count, persistedPasskeyUserIds.Count, missingRunUsers, unexpectedUsers, unexpectedPasskeys);
    }

    private static async Task AssertKnownSyntheticFixtureInventoryAsync(
        IServiceProvider services, IReadOnlyCollection<string> runFixtureIds)
    {
        var knownTargetIds = (Environment.GetEnvironmentVariable("BITSPRINT_TEST_KNOWN_FIXTURE_IDS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PostgresIdentityDbContext>();
        var persistedUserIds = await db.Users.AsNoTracking().Select(user => user.Id).ToListAsync();
        var persistedPasskeyUserIds = await db.Set<IdentityUserPasskey<string>>().AsNoTracking()
            .Select(passkey => passkey.UserId).ToListAsync();

        var inventory = EvaluateStorageInventory(persistedUserIds, persistedPasskeyUserIds, runFixtureIds, knownTargetIds);
        Assert.True(inventory.MissingRunUsers == 0,
            $"Expected all run synthetic fixtures in PostgreSQL (missing={inventory.MissingRunUsers}, totalUsers={inventory.TotalUsers}).");
        Assert.True(inventory.UnexpectedUsers == 0,
            $"SC-004 storage inventory found unaccounted-for Identity user rows (totalUsers={inventory.TotalUsers}, unexpectedUsers={inventory.UnexpectedUsers}).");
        Assert.True(inventory.UnexpectedPasskeys == 0,
            $"SC-004 storage inventory found unaccounted-for passkey rows (totalPasskeys={inventory.TotalPasskeys}, unexpectedPasskeys={inventory.UnexpectedPasskeys}).");
    }

    private async Task<AccountState> RegisterConfirmAndSignInAsync(HttpClient client, AccountFixture fixture)
    {
        var linkIndex = mail.ConfirmationLinks.Count;
        await RegisterAsync(client, fixture);
        var saved = await GetAccountByEmailAsync(host.Services, fixture.Email);
        Assert.NotNull(saved);
        Assert.False(saved.Confirmed);

        var confirmLink = mail.ConfirmationLinks[linkIndex];
        using var confirm = await client.GetAsync(confirmLink.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("Account confirmed", await confirm.Content.ReadAsStringAsync());

        using var login = await SignInAsync(client, fixture.Email);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.True(HasApplicationCookie(host.Services, login));
        return saved with { Confirmed = true };
    }

    private async Task RegisterAsync(HttpClient client, AccountFixture fixture)
    {
        host.TrackSignup(fixture);
        using var response = await PostFormAsync(client, RegisterPath, "register", new()
        {
            ["Input.Email"] = fixture.Email,
            ["Input.UserName"] = fixture.Alias,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = password,
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private Task<HttpResponseMessage> SignInAsync(HttpClient client, string email) =>
        PostFormAsync(client, LoginPath, "login", new()
        {
            ["Input.Email"] = email,
            ["Input.Password"] = password,
        });

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string path, string handler, Dictionary<string, string> fields)
    {
        fields["_handler"] = handler;
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Add("Origin", "https://localhost");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private static async Task AssertStoredPasswordHashVerifiedAsync(
        IServiceProvider services, string userId, string suppliedPassword)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        Assert.NotNull(user);
        Assert.True(!string.IsNullOrWhiteSpace(user.PasswordHash), "Stored password hash was missing.");
        Assert.True(!string.Equals(user.PasswordHash, suppliedPassword, StringComparison.Ordinal),
            "Stored password hash matched plaintext input.");
        var verification = hasher.VerifyHashedPassword(user, user.PasswordHash!, suppliedPassword);
        Assert.True(verification is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded,
            "Stored password hash failed Identity password verification.");
    }

    private static async Task<AccountState?> GetAccountByEmailAsync(IServiceProvider services, string email)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByEmailAsync(email);
        return user is null ? null : new(user.Id, user.Email, user.UserName, user.NormalizedUserName,
            user.NormalizedEmail, user.EmailConfirmed);
    }

    private static async Task<AccountState?> GetAccountByIdAsync(IServiceProvider services, string userId)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        return user is null ? null : new(user.Id, user.Email, user.UserName, user.NormalizedUserName,
            user.NormalizedEmail, user.EmailConfirmed);
    }

    private static bool HasApplicationCookie(IServiceProvider services, HttpResponseMessage response)
    {
        var cookieName = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
        return response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(value => SetCookieHeaderValue.Parse(value).Name.Value == cookieName);
    }

    private void AssertSanitizedHtml(string html)
    {
        Assert.DoesNotContain("storage-unavailable.invalid", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Npgsql", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Postgres", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConnectionStrings", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(password, WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    private static string ExtractStatusAlert(string html)
    {
        var match = Regex.Match(html, "<div class=\"alert alert-[^\"]+\" role=\"alert\">(?<text>.*?)</div>",
            RegexOptions.Singleline);
        Assert.True(match.Success, "Expected a status alert in the response.");
        return match.Groups["text"].Value.Trim();
    }

    private static string ResolveLegacySqlitePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Data", "app.db");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate tracked legacy Data/app.db from test output directory.");
    }

    private static async Task<string> ComputeFileSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash);
    }

    internal sealed record StorageInventoryResult(
        int TotalUsers, int TotalPasskeys, int MissingRunUsers, int UnexpectedUsers, int UnexpectedPasskeys);

    private sealed record AccountState(
        string Id, string? Email, string? Alias, string? NormalizedAlias, string? NormalizedEmail, bool Confirmed);

    private sealed class CaptureEmailSender : IEmailSender<ApplicationUser>
    {
        public int Attempts { get; private set; }
        public List<Uri> ConfirmationLinks { get; } = [];
        public Uri? LastChangeLink { get; private set; }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            Attempts++;
            var uri = new Uri(WebUtility.HtmlDecode(confirmationLink));
            if (uri.AbsolutePath.EndsWith("/ConfirmEmailChange", StringComparison.OrdinalIgnoreCase))
            {
                LastChangeLink = uri;
            }
            else
            {
                ConfirmationLinks.Add(uri);
            }

            return Task.CompletedTask;
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink)
        {
            Attempts++;
            return Task.CompletedTask;
        }

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode)
        {
            Attempts++;
            return Task.CompletedTask;
        }
    }
}
