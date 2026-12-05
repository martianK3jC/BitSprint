using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using System.Buffers.Text;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class AccountRequestOfflineTests
{
    private const string Origin = "https://localhost";
    private const string OptionsPath = "/Account/PasskeyRequestOptions";
    private static readonly ApplicationUser KnownUser = new() { Email = "known@example.invalid" };
    private static readonly byte[] KnownCredentialId = new byte[32];

    [Theory]
    [InlineData("Display Name <student@example.invalid>")]
    [InlineData("student@example.invalid ")]
    [InlineData("student.@example.invalid")]
    [InlineData("\"\"@example.invalid")]
    public async Task SignupRejectsAnAddressThatCannotBeUsedForConfirmation(string email)
    {
        await using var app = new OfflineApp();
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        using var response = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = email,
            ["Input.UserName"] = "Student_1",
            ["Input.Password"] = "Offline.Test-Password2",
            ["Input.ConfirmPassword"] = "Offline.Test-Password2",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Enter a valid email address without a display name or surrounding spaces.",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DirectedOptionsKeepTheCredentialAndBindUnknownEmailsAwayFromDiscovery()
    {
        await using var app = new OfflineApp();
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        var (knownIds, knownUserId) = await RequestOptionsAsync("known@example.invalid");
        var (unknownIds, unknownUserId) = await RequestOptionsAsync("missing@example.invalid");
        var (repeatIds, _) = await RequestOptionsAsync("MISSING@EXAMPLE.INVALID");
        var (discoveryIds, discoveryUserId) = await RequestOptionsAsync("");

        Assert.Contains(Base64Url.EncodeToString(KnownCredentialId), knownIds);
        Assert.DoesNotContain(Base64Url.EncodeToString(KnownCredentialId), unknownIds);
        Assert.Equal(64, knownIds.Length);
        Assert.Equal(knownIds.Select(id => id.Length).Order(), unknownIds.Select(id => id.Length).Order());
        Assert.Equal(unknownIds, repeatIds);
        Assert.Equal(KnownUser.Id, knownUserId);
        Assert.Equal(KnownUser.Id.Length, unknownUserId?.Length);
        Assert.StartsWith("!", unknownUserId);
        Assert.Empty(discoveryIds);
        Assert.Null(discoveryUserId);

        async Task<(string[] Ids, string? UserId)> RequestOptionsAsync(string email)
        {
            using var response = await PostAsync(client, OptionsPath, new() { ["email"] = email });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var options = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var ids = options.RootElement.GetProperty("allowCredentials").EnumerateArray().Select(credential =>
            {
                Assert.Equal("public-key", credential.GetProperty("type").GetString());
                Assert.False(credential.TryGetProperty("transports", out _));
                return credential.GetProperty("id").GetString()!;
            }).ToArray();

            // Inspect the ticket through the same data protector as local Identity.
            var cookies = response.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value));
            var cookieOptions = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.TwoFactorUserIdScheme);
            var cookie = Assert.Single(cookies, item => item.Name.Value == cookieOptions.Cookie.Name);
            var ticket = cookieOptions.TicketDataFormat.Unprotect(cookie.Value.Value);
            Assert.NotNull(ticket);
            using var state = JsonDocument.Parse(ticket.Properties.Items["PasskeyState"]!);
            var userId = state.RootElement.TryGetProperty("userId", out var userIdProperty)
                ? userIdProperty.GetString()
                : null;
            return (ids, userId);
        }
    }

    [Theory]
    [InlineData("not-an-email", true, 0)]
    [InlineData("STUDENT@EXAMPLE.INVALID", true, 0)]
    [InlineData("KNOWN@EXAMPLE.INVALID", true, 0)]
    [InlineData("available@example.invalid", false, 1)]
    public async Task EmailChangeRequestChecksDestinationAndDelivery(string address, bool delivers, int attempts)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var sender = new OfflineEmailSender(delivers);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        using var response = await PostAsync(client, "/Account/Manage/Email", new()
        {
            ["_handler"] = "change-email", ["Input.NewEmail"] = address,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Please check your email.", html);
        Assert.DoesNotContain("Simulated delivery failure", html);
        Assert.Equal(attempts, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal("student@example.invalid", fixture.User.Email);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManageEmailShowsRetryWhenAccountLookupFails(bool submit)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        fixture.FailIdLookup = true;
        using var response = submit
            ? await PostAsync(client, "/Account/Manage/Email", new()
            {
                ["_handler"] = "change-email", ["Input.NewEmail"] = "new@example.invalid",
            })
            : await client.GetAsync("/Account/Manage/Email");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Could not load your email settings right now. Please try again later.", page);
        Assert.Contains("<fieldset disabled", page);
        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, page);
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal("student@example.invalid", fixture.User.Email);
    }

    [Fact]
    public async Task CommittedEmailChangeShowsSignInGuidanceWhenClaimsLookupFails()
    {
        var fixture = new AccountFixture { EmailChangeOutcome = "claims-failed" };
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        using var requested = await PostAsync(client, "/Account/Manage/Email", new()
        {
            ["_handler"] = "change-email", ["Input.NewEmail"] = "new@example.invalid",
        });
        Assert.Equal(1, sender.DeliveredConfirmations);
        var path = new Uri(WebUtility.HtmlDecode(sender.LastConfirmationLink!)).PathAndQuery;

        using var response = await PostAsync(client, path, new() { ["_handler"] = "confirm-email-change" });

        Assert.Equal(1, fixture.Updates);
        Assert.Equal("new@example.invalid", fixture.User.Email);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Your email has been changed. Please sign in again with your new email address.", page);
        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, page);
        Assert.False(HasApplicationCookie(app, response));
    }

    private static bool HasApplicationCookie(OfflineApp app, HttpResponseMessage response)
    {
        var cookieName = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
        return response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(value => SetCookieHeaderValue.Parse(value).Name.Value == cookieName);
    }

    [Theory]
    [InlineData("get", 0)]
    [InlineData("post", 1)]
    [InlineData("tampered", 0)]
    [InlineData("wrong-account", 0)]
    [InlineData("occupied", 0)]
    [InlineData("cross-origin", 0)]
    [InlineData("conflict", 0)]
    [InlineData("unique-index", 0)]
    [InlineData("save-failed", 0)]
    [InlineData("save-committed", 1)]
    [InlineData("reread-failed", 0)]
    [InlineData("stamp-mismatch", 1)]
    [InlineData("expired", 0)]
    [InlineData("malformed", 0)]
    [InlineData("missing", 0)]
    [InlineData("anonymous", 0)]
    public async Task OpeningEmailChangeLinkDoesNotSave(string action, int updates)
    {
        const string invalidLink = "This email change link is invalid or expired.";
        const string retry = "We couldn't confirm the email change. Check your current email in Manage Email before trying again.";
        var fixture = new AccountFixture { EmailChangeOutcome = action };
        var sender = new OfflineEmailSender(true);
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var destination = action == "occupied" ? "known@example.invalid" : "new@example.invalid";
        var token = await users.GenerateChangeEmailTokenAsync(fixture.User, destination);
        var path = ConfirmationPath(
            action == "tampered" ? "tampered@example.invalid" : destination, token,
            action == "wrong-account" ? "different-account" : fixture.User.Id);
        const string alternateDestination = "alternate@example.invalid";
        string? alternatePath = null;
        if (action == "post")
        {
            var alternateToken = await users.GenerateChangeEmailTokenAsync(fixture.User, alternateDestination);
            alternatePath = ConfirmationPath(alternateDestination, alternateToken, fixture.User.Id);
            using var requested = await PostAsync(client, "/Account/Manage/Email", new()
            {
                ["_handler"] = "change-email", ["Input.NewEmail"] = destination,
            });
            Assert.Contains("Please check your email.", await requested.Content.ReadAsStringAsync());
            Assert.Equal(destination, sender.LastConfirmationRecipient);
            path = new Uri(WebUtility.HtmlDecode(sender.LastConfirmationLink!)).PathAndQuery;
        }
        if (action == "expired")
        {
            app.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
                .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        }
        if (action == "malformed") path = path[..path.LastIndexOf("code=", StringComparison.Ordinal)] + "code=%25";
        if (action == "missing") path = path[..path.LastIndexOf("code=", StringComparison.Ordinal)];
        if (action == "anonymous")
        {
            using var anonymous = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
            using var denied = await PostAsync(anonymous, path, new() { ["_handler"] = "confirm-email-change" });
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal(0, fixture.Updates);
            return;
        }
        using var response = await client.GetAsync(path);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal("student@example.invalid", fixture.User.Email);
        Assert.False(HasApplicationCookie(app, response));
        if (action == "get")
        {
            return;
        }

        var linkRejectedDuringRender = action is "missing" or "wrong-account";
        if (linkRejectedDuringRender)
        {
            await AssertEmailChangeFeedbackAsync(response, invalidLink);
        }

        if (action == "cross-origin")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["_handler"] = "confirm-email-change" }),
            };
            request.Headers.Add("Origin", "https://another-site.invalid");
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var rejected = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(0, fixture.Updates);
            return;
        }

        var id = fixture.User.Id;
        using var post = await PostAsync(client, path, new() { ["_handler"] = "confirm-email-change" });
        var expectsSuccess = action is "post" or "save-committed";
        var expectedFeedback = action switch
        {
            "post" or "save-committed" => "Your email has been changed.",
            "occupied" or "unique-index" => "That email address is unavailable.",
            "conflict" or "save-failed" or "reread-failed" or "stamp-mismatch" => retry,
            _ => invalidLink,
        };
        if (linkRejectedDuringRender)
        {
            Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        }
        else
        {
            await AssertEmailChangeFeedbackAsync(post, expectedFeedback);
        }
        Assert.Equal(action is "save-failed" or "save-committed" or "reread-failed" or "stamp-mismatch" ? 1 : 0,
            fixture.FreshRecoveryReads);
        Assert.Equal(updates, fixture.Updates);
        Assert.Equal(updates == 1 ? destination : "student@example.invalid", fixture.User.Email);
        Assert.Equal(id, fixture.User.Id);
        Assert.Equal("Student_1", fixture.User.UserName);
        Assert.Equal("STUDENT_1", fixture.User.NormalizedUserName);
        Assert.Equal(expectsSuccess, HasApplicationCookie(app, post));
        if (expectsSuccess)
        {
            Assert.Equal("NEW@EXAMPLE.INVALID", fixture.User.NormalizedEmail);
            Assert.True(fixture.User.EmailConfirmed);
            using var replay = await PostAsync(client, path, new() { ["_handler"] = "confirm-email-change" });
            await AssertEmailChangeFeedbackAsync(replay, invalidLink);
            Assert.Equal(1, fixture.Updates);
            Assert.False(HasApplicationCookie(app, replay));
            if (alternatePath is not null)
            {
                using var stale = await PostAsync(client, alternatePath, new() { ["_handler"] = "confirm-email-change" });
                await AssertEmailChangeFeedbackAsync(stale, invalidLink);
                Assert.False(HasApplicationCookie(app, stale));
                Assert.Equal(1, fixture.Updates);
                Assert.Equal(destination, fixture.User.Email);
            }
            using var fresh = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
            using var oldLogin = await PostAsync(fresh, "/Account/Login", new()
            {
                ["_handler"] = "login", ["Input.Email"] = "student@example.invalid", ["Input.Password"] = AccountFixture.Password,
            });
            Assert.Equal(HttpStatusCode.OK, oldLogin.StatusCode);
            using var newLogin = await PostAsync(fresh, "/Account/Login", new()
            {
                ["_handler"] = "login", ["Input.Email"] = destination, ["Input.Password"] = AccountFixture.Password,
            });
            Assert.Equal(HttpStatusCode.Redirect, newLogin.StatusCode);
            using var oldRecovery = await PostEmailAsync(fresh, "/Account/ForgotPassword", "forgot-password", "student@example.invalid");
            Assert.Equal(0, sender.ResetAttempts);
            using var newRecovery = await PostEmailAsync(fresh, "/Account/ForgotPassword", "forgot-password", destination);
            Assert.Equal(1, sender.ResetAttempts);
            Assert.Equal(destination, sender.LastResetRecipient);
        }
    }

    private static string ConfirmationPath(string address, string token, string userId) =>
        QueryHelpers.AddQueryString("/Account/ConfirmEmailChange", new Dictionary<string, string?>
        {
            ["userId"] = userId,
            ["email"] = address,
            ["code"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token)),
        });

    private static async Task AssertEmailChangeFeedbackAsync(HttpResponseMessage response, string expectedFeedback)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(expectedFeedback, page);
        Assert.DoesNotContain("Simulated", page);
    }

    private static Task<HttpResponseMessage> PostEmailAsync(HttpClient client, string path, string handler, string email) =>
        PostAsync(client, path, new() { ["_handler"] = handler, ["Input.Email"] = email });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class OfflineApp(OfflineEmailSender? sender = null, AccountFixture? account = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:BitSprintPostgres"] =
                    "Host=offline.invalid;Database=offline;Username=offline;Password=offline;SSL Mode=VerifyFull",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IUserStore<ApplicationUser>>();
                services.AddScoped<IUserStore<ApplicationUser>>(provider =>
                    new OfflineUserStore(provider.GetRequiredService<PostgresIdentityDbContext>(), account));
                if (sender is not null)
                {
                    services.RemoveAll<IEmailSender<ApplicationUser>>();
                    services.AddSingleton<IEmailSender<ApplicationUser>>(sender);
                }
            });
        }
    }

    private sealed class AccountFixture
    {
        public const string Password = "Offline.Test-Password2";
        public const string LookupDiagnostic = "Simulated PostgreSQL lookup error.";
        public ApplicationUser User { get; } = new()
        {
            UserName = "Student_1",
            NormalizedUserName = "STUDENT_1",
            Email = "student@example.invalid",
            NormalizedEmail = "STUDENT@EXAMPLE.INVALID",
            SecurityStamp = "offline-test-stamp",
        };
        public bool FailIdLookup { get; set; }
        public int Updates { get; set; }
        public string? EmailChangeOutcome { get; init; }
        public bool RecoveryReadPending { get; set; }
        public int FreshRecoveryReads { get; set; }
    }

    private sealed class OfflineUserStore(PostgresIdentityDbContext context, AccountFixture? account)
        : UserStore<ApplicationUser>(context)
    {
        private ApplicationUser? trackedUser;

        public override Task<ApplicationUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default)
        {
            if (normalizedEmail == "KNOWN@EXAMPLE.INVALID")
            {
                return Task.FromResult<ApplicationUser?>(KnownUser);
            }

            var user = account?.User;
            return Task.FromResult(normalizedEmail == user?.NormalizedEmail ? user : null);
        }

        public override Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default)
        {
            if (account?.FailIdLookup == true)
            {
                throw new NpgsqlException(AccountFixture.LookupDiagnostic);
            }

            var user = account?.User;
            if (user is null || user.Id != userId || account!.EmailChangeOutcome is null)
            {
                return Task.FromResult(user?.Id == userId ? user : null);
            }

            // Within this scope a second lookup sees the same mutable entity.
            if (trackedUser is not null)
            {
                return Task.FromResult<ApplicationUser?>(trackedUser);
            }

            if (account.RecoveryReadPending)
            {
                account.RecoveryReadPending = false;
                account.FreshRecoveryReads++;
                if (account.EmailChangeOutcome == "reread-failed")
                {
                    throw new NpgsqlException(AccountFixture.LookupDiagnostic);
                }
            }

            trackedUser = new ApplicationUser
            {
                Id = user.Id, UserName = user.UserName, NormalizedUserName = user.NormalizedUserName,
                Email = user.Email, NormalizedEmail = user.NormalizedEmail, EmailConfirmed = user.EmailConfirmed,
                SecurityStamp = user.SecurityStamp, PasswordHash = user.PasswordHash,
            };
            return Task.FromResult<ApplicationUser?>(trackedUser);
        }

        public override Task<IList<Claim>> GetClaimsAsync(ApplicationUser user, CancellationToken cancellationToken = default)
        {
            if (account is { EmailChangeOutcome: "claims-failed", Updates: 1 })
            {
                throw new NpgsqlException(AccountFixture.LookupDiagnostic);
            }

            return Task.FromResult<IList<Claim>>([]);
        }

        public override Task<IList<UserPasskeyInfo>> GetPasskeysAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<UserPasskeyInfo>>(user.Id == KnownUser.Id
                ? [new(KnownCredentialId, [], DateTimeOffset.UnixEpoch, 0, ["usb"], true, false, false, [], [])]
                : []);

        public override Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default) =>
            account is null
                ? throw new InvalidOperationException("An invalid signup must stop before looking up the username.")
                : Task.FromResult(normalizedUserName == account.User.NormalizedUserName ? account.User : null);

        public override Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This test store must never persist an account.");

        public override Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken = default)
        {
            if (account?.EmailChangeOutcome is { } outcome && user.Id == account.User.Id)
            {
                if (outcome == "conflict")
                {
                    return Task.FromResult(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));
                }

                if (outcome == "unique-index")
                {
                    throw new Microsoft.EntityFrameworkCore.DbUpdateException("Simulated conflicting claim.",
                        new PostgresException("Simulated unique index conflict.", "ERROR", "ERROR",
                            PostgresErrorCodes.UniqueViolation, schemaName: PostgresIdentityDbContext.Schema,
                            tableName: "AspNetUsers", constraintName: "EmailIndex"));
                }

                if (outcome is "save-failed" or "reread-failed")
                {
                    account.RecoveryReadPending = true;
                    throw new NpgsqlException("Simulated lost save response.");
                }

                account.User.Email = user.Email;
                account.User.NormalizedEmail = user.NormalizedEmail;
                account.User.EmailConfirmed = user.EmailConfirmed;
                account.User.SecurityStamp = outcome == "stamp-mismatch" ? "different-write-stamp" : user.SecurityStamp;
                account.Updates++;
                if (outcome is "save-committed" or "stamp-mismatch")
                {
                    account.RecoveryReadPending = true;
                    throw new NpgsqlException("Simulated lost save response.");
                }

                return Task.FromResult(IdentityResult.Success);
            }

            throw new InvalidOperationException("Only the seeded account fixture can be updated.");
        }
    }

    private sealed class OfflineEmailSender(bool sendSucceeds) : IEmailSender<ApplicationUser>
    {
            public int Attempts { get; private set; }
        public int DeliveredConfirmations { get; private set; }
        public int ResetAttempts { get; private set; }
        public string? LastConfirmationRecipient { get; private set; }
        public string? LastConfirmationLink { get; private set; }
        public string? LastResetRecipient { get; private set; }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            Attempts++;
            LastConfirmationRecipient = email;
            if (sendSucceeds)
            {
                DeliveredConfirmations++;
                LastConfirmationLink = confirmationLink;
            }

            return DeliveryResult();
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink)
        {
            ResetAttempts++;
            LastResetRecipient = email;
            return DeliveryResult();
        }

        private Task DeliveryResult() => sendSucceeds ? Task.CompletedTask
            : Task.FromException(new InvalidOperationException("Simulated delivery failure."));

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
            throw new InvalidOperationException("Signup should not send a password reset code.");
    }
}
