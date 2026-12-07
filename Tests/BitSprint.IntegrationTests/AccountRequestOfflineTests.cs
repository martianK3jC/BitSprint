using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitSprint.Components.Account;
using BitSprint.Data;
using BitSprint.Deployment;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class AccountRequestOfflineTests
{
    private const string Origin = "https://localhost";
    private const string OptionsPath = "/Account/PasskeyRequestOptions";
    private static readonly ApplicationUser KnownUser = new() { Email = "known@example.invalid" };
    private static readonly byte[] KnownCredentialId = new byte[32];

    [Theory]
    [InlineData("/Account/Register")]
    [InlineData("/account/register/")]
    [InlineData("/Account/Register?ReturnUrl=%2Fapp")]
    [InlineData("/Account/RegisterConfirmation")]
    [InlineData("/Account/ConfirmEmail")]
    [InlineData("/Account/ConfirmEmail?userId=1&code=abc")]
    [InlineData("/Account/ConfirmEmailChange")]
    [InlineData("/Account/ResendEmailConfirmation")]
    [InlineData("/Account/ForgotPassword")]
    [InlineData("/Account/ForgotPasswordConfirmation")]
    [InlineData("/Account/ResetPassword")]
    [InlineData("/Account/ResetPasswordConfirmation")]
    [InlineData("/Account/InvalidPasswordReset")]
    [InlineData("/Account/Manage/Email")]
    [InlineData("/Account/ExternalLogin")]
    [InlineData("/Account/PerformExternalLogin")]
    [InlineData("/Account/Manage/ExternalLogins")]
    [InlineData("/Account/Manage/LinkExternalLogin")]
    public async Task ControlledDemoRejectsUnavailableAccountRoutes(string path)
    {
        await using var app = new OfflineApp(settings: new Dictionary<string, string?>
        {
            ["ControlledDemo:Enabled"] = "true",
        });
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var get = await client.GetAsync(path);
        using var post = await client.PostAsync(path, new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoginRemainsAvailableAndShowsOnlySupportedActions(bool demoEnabled)
    {
        await using var app = new OfflineApp(settings: new Dictionary<string, string?>
        {
            ["ControlledDemo:Enabled"] = demoEnabled.ToString(),
        });
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var response = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(!demoEnabled, html.Contains("Account/Register", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(!demoEnabled, html.Contains("Account/ForgotPassword", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(!demoEnabled, html.Contains("Account/ResendEmailConfirmation", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DemoModeHidesUnsupportedLinksAcrossLandingNavAndManagePages(bool demoEnabled)
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture, settings: new Dictionary<string, string?>
        {
            ["ControlledDemo:Enabled"] = demoEnabled.ToString(),
        });
        using var anonymous = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var landing = await anonymous.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        var landingHtml = await landing.Content.ReadAsStringAsync();
        Assert.Contains("/Account/Login", landingHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(!demoEnabled, landingHtml.Contains("/Account/Register", StringComparison.OrdinalIgnoreCase));

        using var signedIn = await SignInForManageEmailAsync(app, fixture);
        using var manage = await signedIn.GetAsync("/Account/Manage");
        Assert.Equal(HttpStatusCode.OK, manage.StatusCode);
        var manageHtml = await manage.Content.ReadAsStringAsync();
        Assert.Equal(!demoEnabled, manageHtml.Contains("Account/Manage/Email", StringComparison.OrdinalIgnoreCase));

        using var changePassword = await signedIn.GetAsync("/Account/Manage/ChangePassword");
        Assert.Equal(HttpStatusCode.OK, changePassword.StatusCode);
        var changePasswordHtml = await changePassword.Content.ReadAsStringAsync();
        Assert.Equal(!demoEnabled, changePasswordHtml.Contains("Account/ForgotPassword", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProvisioningCreatesAConfirmedUserWhoCanSignInAndDoesNotReplaceTheirPassword()
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(new OfflineEmailSender(true), fixture, settings: new()
        {
            ["ControlledDemo:Enabled"] = "true",
        });
        await using var scope = app.Services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<DemoAccountProvisioner>();
        const string email = "demo-account@example.invalid";
        const string alias = "Demo_Account";
        Assert.True((await provisioner.CreateAsync(email, alias, AccountFixture.Password)).Succeeded);
        var user = Assert.IsType<ApplicationUser>(fixture.CreatedUser);
        Assert.True(user.EmailConfirmed);
        Assert.NotEqual(AccountFixture.Password, user.PasswordHash);

        Assert.False((await provisioner.CreateAsync(email, alias, "Replacement.Password4")).Succeeded);
        Assert.Same(user, fixture.CreatedUser);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login",
            ["Input.Email"] = email,
            ["Input.Password"] = AccountFixture.Password,
        });
        Assert.True(HasApplicationCookie(app, login));
    }

    [Fact]
    public async Task ProvisioningRejectsNonSyntheticEmailBeforeWriting()
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(new OfflineEmailSender(true), fixture);
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<DemoAccountProvisioner>()
            .CreateAsync("demo@example.com", "Demo_Account", AccountFixture.Password);
        Assert.False(result.Succeeded);
        Assert.Null(fixture.CreatedUser);
    }

    [Fact]
    public async Task HostedReadinessReturnsGenericUnavailableWhenDatabaseCannotConnect()
    {
        using var keys = new OfflineKeyRing();
        await using var app = new OfflineApp(settings: new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "demo.example.invalid",
            ["ControlledDemo:Enabled"] = "true",
            ["ControlledDemo:KeyRingDirectory"] = keys.Path,
            ["RenderHosting:Enabled"] = "true",
            ["RenderHosting:TrustedNetworks:0"] = "192.0.2.10/32",
            ["ConnectionStrings:BitSprintPostgres"] =
                "Host=localhost;Port=1;Database=offline;Username=offline;Password=offline;SSL Mode=VerifyFull",
        });
        using var client = app.CreateClient(new() { BaseAddress = new Uri("http://demo.example.invalid"), AllowAutoRedirect = false });
        using var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("Unavailable", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("192.0.2.10", true)]
    [InlineData("192.0.2.11", false)]
    public async Task OnlyTrustedRenderProxyCanRestoreHttps(string remoteAddress, bool expectHttps)
    {
        using var keys = new OfflineKeyRing();
        await using var app = new OfflineApp(settings: new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "demo.example.invalid",
            ["ControlledDemo:Enabled"] = "true",
            ["ControlledDemo:KeyRingDirectory"] = keys.Path,
            ["RenderHosting:Enabled"] = "true",
            ["RenderHosting:TrustedNetworks:0"] = "192.0.2.10/32",
        });
        var cookies = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always,
            cookies.Get(IdentityConstants.ApplicationScheme).Cookie.SecurePolicy);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always,
            cookies.Get(IdentityConstants.TwoFactorUserIdScheme).Cookie.SecurePolicy);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always,
            cookies.Get(IdentityConstants.TwoFactorRememberMeScheme).Cookie.SecurePolicy);

        var context = await app.Server.SendAsync(request =>
        {
            request.Connection.RemoteIpAddress = IPAddress.Parse(remoteAddress);
            request.Request.Path = "/Account/Login";
            request.Request.Host = new("demo.example.invalid");
            request.Request.Scheme = "http";
            request.Request.Headers["X-Forwarded-Proto"] = "https";
        });
        Assert.Equal(expectHttps ? 200 : 307, context.Response.StatusCode);
        Assert.Equal(expectHttps, context.Response.Headers.ContainsKey("Strict-Transport-Security"));
        if (expectHttps)
        {
            Assert.Contains(context.Response.Headers.SetCookie,
                value => value is not null && value.Contains("; secure", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("wildcard-allowed-hosts")]
    [InlineData("blank-allowed-hosts")]
    [InlineData("mixed-wildcard-allowed-hosts")]
    [InlineData("subdomain-wildcard-allowed-hosts")]
    [InlineData("demo-disabled")]
    [InlineData("missing-trusted-network")]
    [InlineData("zero-prefix-trusted-network")]
    [InlineData("port-zero")]
    [InlineData("port-too-high")]
    public async Task RenderHostingRejectsInvalidStartupConfiguration(string scenario)
    {
        using var keys = new OfflineKeyRing();
        var settings = new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "demo.example.invalid",
            ["ControlledDemo:Enabled"] = "true",
            ["ControlledDemo:KeyRingDirectory"] = keys.Path,
            ["RenderHosting:Enabled"] = "true",
            ["RenderHosting:TrustedNetworks:0"] = "192.0.2.10/32",
            ["PORT"] = "10000",
        };
        switch (scenario)
        {
            case "wildcard-allowed-hosts":
                settings["AllowedHosts"] = "*";
                break;
            case "blank-allowed-hosts":
                settings["AllowedHosts"] = "   ";
                break;
            case "mixed-wildcard-allowed-hosts":
                settings["AllowedHosts"] = "demo.example.invalid;*";
                break;
            case "subdomain-wildcard-allowed-hosts":
                settings["AllowedHosts"] = "*.example.invalid";
                break;
            case "demo-disabled":
                settings["ControlledDemo:Enabled"] = "false";
                break;
            case "missing-trusted-network":
                settings.Remove("RenderHosting:TrustedNetworks:0");
                break;
            case "zero-prefix-trusted-network":
                settings["RenderHosting:TrustedNetworks:0"] = "0.0.0.0/0";
                break;
            case "port-zero":
                settings["PORT"] = "0";
                break;
            case "port-too-high":
                settings["PORT"] = "70000";
                break;
        }

        await using var app = new OfflineApp(settings: settings);
        Assert.Throws<InvalidOperationException>(() => app.Server);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("expired")]
    public async Task DemoKeyRingRejectsEmptyOrExpiredKeyDirectory(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("bitsprint-invalid-keys-");
        try
        {
            if (scenario == "expired")
            {
                using var setup = new ServiceCollection().AddDataProtection()
                    .PersistKeysToFileSystem(directory).Services.BuildServiceProvider();
                setup.GetRequiredService<IKeyManager>().CreateNewKey(
                    DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddMinutes(-1));
            }

            await using var app = new OfflineApp(settings: new Dictionary<string, string?>
            {
                ["ControlledDemo:Enabled"] = "true",
                ["ControlledDemo:KeyRingDirectory"] = directory.FullName,
            });
            Assert.Throws<InvalidOperationException>(() => app.Server);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DemoKeyRingUnprotectsDataAfterAHostRestart()
    {
        using var keys = new OfflineKeyRing();
        var settings = new Dictionary<string, string?>
        {
            ["ControlledDemo:Enabled"] = "true",
            ["ControlledDemo:KeyRingDirectory"] = keys.Path,
        };
        string protectedValue;
        await using (var first = new OfflineApp(settings: settings))
        {
            protectedValue = first.Services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("offline.rehearsal").Protect("test data");
        }
        Assert.Equal(keys.KeyId, new Guid(WebEncoders.Base64UrlDecode(protectedValue).AsSpan(4, 16)));
        await using var second = new OfflineApp(settings: settings);
        Assert.Equal("test data", second.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("offline.rehearsal").Unprotect(protectedValue));
        Assert.Single(Directory.EnumerateFiles(keys.Path, "*.xml"));
    }

    private sealed class OfflineKeyRing : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bitsprint-offline-keys-");

        public OfflineKeyRing()
        {
            using var setup = new ServiceCollection().AddDataProtection()
                .PersistKeysToFileSystem(directory).Services.BuildServiceProvider();
            KeyId = setup.GetRequiredService<IKeyManager>().CreateNewKey(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)).KeyId;
        }

        public Guid KeyId { get; }
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("delete-result")]
    [InlineData("delete-exception")]
    [InlineData("alias-mismatch")]
    [InlineData("id-mismatch")]
    public async Task SignupCleanupChecksRemainingFixturesAfterFirstFailure(string firstFailure)
    {
        var cleanup = new SignupCleanupFixture(firstFailure);
        var account = new AccountFixture { SignupCleanup = cleanup };
        await using var app = new OfflineApp(account: account);
        KeyValuePair<string, string>[] candidates =
        [
            new(SignupCleanupFixture.FirstId, SignupCleanupFixture.FirstAlias),
            new(account.User.Id, account.User.NormalizedUserName!),
        ];

        var exception = await Record.ExceptionAsync(() => FoundationTestHost.CleanUpSignupsAsync(app.Services, candidates));

        Assert.Equal(new[] { SignupCleanupFixture.FirstId, account.User.Id }, cleanup.Lookups);
        Assert.NotSame(cleanup.LookupStores[0], cleanup.LookupStores[1]);
        var expectedDeletes = firstFailure is "delete-result" or "delete-exception"
            ? new[] { SignupCleanupFixture.FirstId, account.User.Id }
            : new[] { account.User.Id };
        Assert.Equal(expectedDeletes, cleanup.Deletes);
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal("Could not complete synthetic account cleanup (1 failed).", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("invalid")]
    [InlineData("expired")]
    [InlineData("malformed")]
    [InlineData("missing")]
    [InlineData("unknown-account")]
    public async Task ConfirmationPageShowsCloseTabGuidanceOnlyAfterSuccess(string linkState)
    {
        var fixture = new AccountFixture();
        var user = fixture.User;
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var token = await users.GenerateEmailConfirmationTokenAsync(user);
        if (linkState == "expired")
        {
            app.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
                .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        }

        var code = linkState switch
        {
            "invalid" => Base64Url.EncodeToString("invalid-test-token"u8),
            "malformed" => "!",
            "missing" => null,
            _ => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token))
        };
        var link = QueryHelpers.AddQueryString("/Account/ConfirmEmail", new Dictionary<string, string?>
        {
            ["userId"] = linkState == "unknown-account" ? Guid.NewGuid().ToString() : user.Id,
            ["code"] = code
        });

        using var response = await client.GetAsync(link);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (linkState == "valid")
        {
            Assert.Contains("<h1>Account confirmed</h1>", body);
            Assert.Contains("You can close this tab and return to BitSprint to sign in.", body);
            Assert.True(user.EmailConfirmed);
        }
        else
        {
            Assert.Contains("Error confirming your email.", body);
            Assert.DoesNotContain("Account confirmed", body);
            Assert.DoesNotContain("close this tab", body);
            Assert.False(user.EmailConfirmed);
        }

        Assert.DoesNotContain("<nav", body);
        Assert.DoesNotContain("class=\"sidebar", body);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("invalid")]
    [InlineData("expired")]
    public async Task RepeatConfirmationLinkRequiresValidTokenAndSkipsSecondUpdate(string linkState)
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var token = await users.GenerateEmailConfirmationTokenAsync(fixture.User);
        var validLink = ConfirmationLink(token);

        var firstPage = await client.GetStringAsync(validLink);
        Assert.Contains("<h1>Account confirmed</h1>", firstPage);
        Assert.True(fixture.User.EmailConfirmed);
        Assert.Equal(1, fixture.Updates);

        if (linkState == "expired")
        {
            app.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
                .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        }

        var repeatLink = linkState == "invalid" ? ConfirmationLink("invalid-test-token") : validLink;
        var repeatPage = await client.GetStringAsync(repeatLink);
        Assert.Equal(1, fixture.Updates);
        Assert.True(fixture.User.EmailConfirmed);
        if (linkState == "valid")
        {
            Assert.Contains("<h1>Email already confirmed</h1>", repeatPage);
            Assert.Contains("You can close this tab and return to BitSprint to sign in.", repeatPage);
        }
        else
        {
            Assert.Contains("Error confirming your email.", repeatPage);
            Assert.DoesNotContain("Email already confirmed", repeatPage);
            Assert.DoesNotContain("close this tab", repeatPage);
        }

        string ConfirmationLink(string linkToken) => QueryHelpers.AddQueryString("/Account/ConfirmEmail",
            new Dictionary<string, string?>
            {
                ["userId"] = fixture.User.Id,
                ["code"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(linkToken))
            });
    }

    [Theory]
    [InlineData("lookup-failed")]
    [InlineData("save-failed")]
    [InlineData("db-update-failed")]
    public async Task ConfirmEmailReturnsSafeRetryDuringStorageFailure(string failure)
    {
        var fixture = new AccountFixture
        {
            UpdateFailure = failure switch
            {
                "save-failed" => UpdateFailure.StorageUnavailable,
                "db-update-failed" => UpdateFailure.DatabaseUpdate,
                _ => UpdateFailure.None,
            },
        };
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var token = await users.GenerateEmailConfirmationTokenAsync(fixture.User);
        var link = QueryHelpers.AddQueryString("/Account/ConfirmEmail", new Dictionary<string, string?>
        {
            ["userId"] = fixture.User.Id,
            ["code"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token)),
        });

        if (failure == "lookup-failed")
        {
            fixture.FailIdLookup = true;
        }

        using var response = await client.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Could not confirm your email right now. Please try again later.", body);
        Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", body);
        Assert.DoesNotContain("Account confirmed", body);
        Assert.DoesNotContain("close this tab", body);
        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, body);
        Assert.DoesNotContain("Simulated password write failure.", body);
        Assert.DoesNotContain("Simulated EF write failure.", body);
        Assert.DoesNotContain("<nav", body);
        Assert.False(fixture.User.EmailConfirmed);
        Assert.Equal(0, fixture.Updates);
    }

    [Fact]
    public void StorageInventoryCheckCountsKnownAndUnexpectedRecords()
    {
        var clean = AccountPersistenceTests.EvaluateStorageInventory(
            persistedUserIds: ["run-1", "run-2", "known-1"],
            persistedPasskeyUserIds: ["run-1"],
            runFixtureIds: ["run-1", "run-2"],
            knownTargetFixtureIds: ["known-1"]);
        Assert.Equal(new(3, 1, 0, 0, 0), clean);

        var mismatched = AccountPersistenceTests.EvaluateStorageInventory(
            persistedUserIds: ["run-1", "unexpected-user"],
            persistedPasskeyUserIds: ["unexpected-user"],
            runFixtureIds: ["run-1", "run-2"],
            knownTargetFixtureIds: []);
        Assert.Equal(new(2, 1, 1, 1, 1), mismatched);
    }

    [Fact]
    public async Task RegisterReturnsSafeRetryDuringStorageOutage()
    {
        var fixture = new AccountFixture { FailLookup = true, FailIdLookup = true };
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var response = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = "outage-student@example.invalid",
            ["Input.UserName"] = "Outage_Student",
            ["Input.Password"] = AccountFixture.Password,
            ["Input.ConfirmPassword"] = AccountFixture.Password,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("We couldn't confirm that registration went through. Try again later or use Resend email confirmation.", body);
        Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", body);
        Assert.DoesNotContain("Confirmation link sent.", body);
        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, body);
        Assert.Equal(0, sender.Attempts);
        Assert.Null(fixture.CreatedUser);
    }

    [Theory]
    [InlineData(true, false, "Confirmation link sent. Check your email to finish signing up.")]
    [InlineData(false, false, "We couldn't send a confirmation link. Use Resend email confirmation to try again.")]
    [InlineData(true, true, "If you still need a confirmation link, use Resend email confirmation.")]
    public async Task SignupFeedbackReflectsTheSendOutcome(bool sendSucceeds, bool cooldownActive, string expected)
    {
        const string address = "student@example.invalid";
        const string confirmationPath = "/Account/RegisterConfirmation";
        const string sentNotice = "Confirmation link sent.";
        var sender = new OfflineEmailSender(sendSucceeds);
        await using var app = new OfflineApp(sender);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        if (cooldownActive)
        {
            var cooldown = app.Services.GetRequiredService<ConfirmationSendCooldown>();
            Assert.True(cooldown.TryBeginAttempt(new ApplicationUser { Email = address, NormalizedEmail = address.ToUpperInvariant() }));
        }

        using var response = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = address,
            ["Input.UserName"] = "Student_1",
            ["Input.Password"] = "Offline.Test-Password2",
            ["Input.ConfirmPassword"] = "Offline.Test-Password2",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(cooldownActive ? 0 : 1, sender.Attempts);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(expected, body);
        Assert.DoesNotContain("Your account was saved", body);

        if (sendSucceeds && !cooldownActive)
        {
            Assert.Contains("class=\"alert alert-success\" role=\"alert\"", body);
            Assert.Equal(confirmationPath, response.RequestMessage!.RequestUri!.AbsolutePath);
            Assert.DoesNotContain(sentNotice, await client.GetStringAsync(confirmationPath));
        }
        else
        {
            Assert.DoesNotContain(sentNotice, body);
            Assert.Contains("Account/ResendEmailConfirmation", body);
            if (!sendSucceeds)
            {
                Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", body);
            }
        }
    }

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
    [InlineData("missing@example.invalid", false, true, 0)]
    [InlineData("student@example.invalid", true, true, 0)]
    [InlineData("STUDENT@EXAMPLE.INVALID", false, true, 1)]
    [InlineData("student@example.invalid", false, false, 1)]
    public async Task ResendUsesTheSameFeedbackRegardlessOfAccountOrDelivery(
        string email, bool confirmed, bool deliverySucceeds, int expectedAttempts)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = confirmed;
        var sender = new OfflineEmailSender(deliverySucceeds);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        await AssertNeutralResendAsync(client, email);

        Assert.Equal(expectedAttempts, sender.Attempts);
        Assert.Equal(deliverySucceeds ? expectedAttempts : 0, sender.DeliveredConfirmations);
        if (expectedAttempts > 0)
        {
            Assert.Equal(fixture.User.Email, sender.LastConfirmationRecipient);
        }
    }

    [Fact]
    public async Task ResendSharesTheSignupReservationForTheNormalizedEmail()
    {
        const string email = "new-student@example.invalid";
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(true);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        using var signup = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = email,
            ["Input.UserName"] = "New_Student",
            ["Input.Password"] = AccountFixture.Password,
            ["Input.ConfirmPassword"] = AccountFixture.Password,
        });

        Assert.Equal(HttpStatusCode.OK, signup.StatusCode);
        Assert.Equal(email, fixture.CreatedUser?.Email);
        Assert.Equal(1, sender.DeliveredConfirmations);

        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, email.ToUpperInvariant());
        Assert.Equal(1, sender.Attempts);

        clock.Advance(TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, email);
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(2, sender.DeliveredConfirmations);
    }

    [Fact]
    public async Task FailedResendConsumesOneFullReservation()
    {
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(false);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        await AssertNeutralResendAsync(client, "student@example.invalid");
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        sender.SendSucceeds = true;
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, "STUDENT@EXAMPLE.INVALID");
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        clock.Advance(TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, "student@example.invalid");
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(1, sender.DeliveredConfirmations);
    }

    [Fact]
    public async Task ResendRendersEquivalentFixedCountdownForAllValidSubmissions()
    {
        var scenarios = new (string Name, string Email, bool Confirmed, bool DeliverySucceeds, bool PreReserve, int ExpectedAttempts)[]
        {
            ("unknown", "missing@example.invalid", false, true, false, 0),
            ("confirmed", "student@example.invalid", true, true, false, 0),
            ("eligible-sent", "STUDENT@EXAMPLE.INVALID", false, true, false, 1),
            ("eligible-failed", "student@example.invalid", false, false, false, 1),
            ("in-cooldown", "student@example.invalid", false, true, true, 0),
        };

        string? baselineControlMarkup = null;

        foreach (var scenario in scenarios)
        {
            var fixture = new AccountFixture();
            fixture.User.EmailConfirmed = scenario.Confirmed;
            var sender = new OfflineEmailSender(scenario.DeliverySucceeds);
            var clock = new TestClock();
            await using var app = new OfflineApp(sender, fixture, clock);
            using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

            if (scenario.PreReserve)
            {
                var cooldown = app.Services.GetRequiredService<ConfirmationSendCooldown>();
                Assert.True(cooldown.TryBeginAttempt(fixture.User));
                clock.Advance(TimeSpan.FromSeconds(17));
            }

            if (baselineControlMarkup is null)
            {
                var loginPage = await client.GetStringAsync("/Account/Login");
                var loginScriptPath = ExtractResendScriptSrc(loginPage);
                Assert.EndsWith(".razor.js", loginScriptPath, StringComparison.Ordinal);
            }

            var initialPage = await client.GetStringAsync("/Account/ResendEmailConfirmation");
            var scriptPath = ExtractResendScriptSrc(initialPage);
            Assert.EndsWith(".razor.js", scriptPath, StringComparison.Ordinal);
            Assert.Equal(
                initialPage.IndexOf("src=\"Components/Account/Pages/ResendEmailConfirmation.", StringComparison.Ordinal),
                initialPage.LastIndexOf("src=\"Components/Account/Pages/ResendEmailConfirmation.", StringComparison.Ordinal));

            var initialControl = ExtractResendCooldownElement(initialPage);
            Assert.Contains("data-duration-seconds=\"60\"", initialControl);
            Assert.DoesNotContain("data-start-cooldown", initialControl);
            Assert.Contains("data-cooldown-button", initialControl);
            Assert.DoesNotContain("data-cooldown-countdown", initialControl);
            Assert.DoesNotContain("resend-cooldown-countdown", initialControl);
            Assert.Contains("role=\"status\"", initialControl);
            Assert.Contains("aria-live=\"polite\"", initialControl);
            Assert.DoesNotContain("disabled", initialControl);

            using var response = await PostEmailAsync(client, "/Account/ResendEmailConfirmation",
                "resend-email-confirmation", scenario.Email);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("If your account needs confirmation, check your email for a confirmation link.", body);
            Assert.DoesNotContain("/Account/ConfirmEmail?", body);
            Assert.Equal(scenario.ExpectedAttempts, sender.Attempts);

            var postedControl = ExtractResendCooldownElement(body);
            Assert.Contains("data-duration-seconds=\"60\"", postedControl);
            Assert.Contains("data-start-cooldown=\"true\"", postedControl);
            Assert.Contains("data-enhance=\"false\"", body);
            Assert.DoesNotContain("disabled", postedControl);
            Assert.DoesNotContain("43", postedControl);

            baselineControlMarkup ??= postedControl;
            Assert.Equal(baselineControlMarkup, postedControl);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("not-an-email", false)]
    [InlineData("student@example.invalid", true)]
    [InlineData("missing@example.invalid", true)]
    public async Task ResendDoesNotStartCountdownOnInvalidInputOrStorageOutage(string email, bool failLookup)
    {
        var fixture = new AccountFixture { FailLookup = failLookup };
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        using var response = await PostEmailAsync(client, "/Account/ResendEmailConfirmation",
            "resend-email-confirmation", email);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var control = ExtractResendCooldownElement(body);
        Assert.Contains("data-duration-seconds=\"60\"", control);
        Assert.DoesNotContain("data-start-cooldown", control);
        Assert.DoesNotContain("If your account needs confirmation, check your email for a confirmation link.", body);
        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, body);
        Assert.Equal(0, sender.Attempts);
    }

    [Fact]
    public async Task ResendEnforcesServerCooldownWithoutJavaScript()
    {
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(true);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        using var first = await PostEmailAsync(client, "/Account/ResendEmailConfirmation",
            "resend-email-confirmation", "student@example.invalid");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("data-start-cooldown=\"true\"", ExtractResendCooldownElement(await first.Content.ReadAsStringAsync()));
        Assert.Equal(1, sender.Attempts);

        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        using var immediateRepeat = await PostEmailAsync(client, "/Account/ResendEmailConfirmation",
            "resend-email-confirmation", "STUDENT@EXAMPLE.INVALID");
        Assert.Equal(HttpStatusCode.OK, immediateRepeat.StatusCode);
        Assert.Contains("data-start-cooldown=\"true\"", ExtractResendCooldownElement(await immediateRepeat.Content.ReadAsStringAsync()));
        Assert.Equal(1, sender.Attempts);

        clock.Advance(TimeSpan.FromTicks(1));
        using var atBoundary = await PostEmailAsync(client, "/Account/ResendEmailConfirmation",
            "resend-email-confirmation", "student@example.invalid");
        Assert.Equal(HttpStatusCode.OK, atBoundary.StatusCode);
        Assert.Contains("data-start-cooldown=\"true\"", ExtractResendCooldownElement(await atBoundary.Content.ReadAsStringAsync()));
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(2, sender.DeliveredConfirmations);
    }

    private static string ExtractResendScriptSrc(string html)
    {
        const string prefix = "src=\"Components/Account/Pages/ResendEmailConfirmation.";
        var start = html.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected ResendEmailConfirmation.razor.js script src attribute in the resend page.");
        start += "src=\"".Length;
        var end = html.IndexOf('"', start);
        Assert.True(end > start, "Expected closing quote on resend countdown script src.");
        var path = html[start..end];
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string ExtractResendCooldownElement(string html)
    {
        const string startTag = "<resend-cooldown";
        const string endTag = "</resend-cooldown>";
        var start = html.IndexOf(startTag, StringComparison.Ordinal);
        Assert.True(start >= 0, "Expected a <resend-cooldown> element in the resend page.");
        var end = html.IndexOf(endTag, start, StringComparison.Ordinal);
        Assert.True(end >= 0, "Expected a closing </resend-cooldown> tag in the resend page.");
        return html[start..(end + endTag.Length)];
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("missing-email")]
    [InlineData("missing-normalized-email")]
    public async Task ManageEmailVerificationRequiresAnEligibleAccount(string state)
    {
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = await SignInForManageEmailAsync(app, fixture);

        fixture.User.EmailConfirmed = state == "confirmed";
        if (state == "missing-email")
        {
            fixture.User.Email = "";
        }
        if (state == "missing-normalized-email")
        {
            fixture.User.NormalizedEmail = null;
        }

        using var response = await SubmitManageVerificationAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, sender.Attempts);
        Assert.DoesNotContain("Verification email sent.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ManageEmailVerificationSharesPublicResendReservation()
    {
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(true);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = await SignInForManageEmailAsync(app, fixture);
        fixture.User.EmailConfirmed = false;

        await AssertNeutralResendAsync(client, "STUDENT@EXAMPLE.INVALID");
        Assert.Equal(1, sender.DeliveredConfirmations);
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        using var blocked = await SubmitManageVerificationAsync(client);
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        Assert.Equal(1, sender.Attempts);
        Assert.DoesNotContain("Verification email sent.", await blocked.Content.ReadAsStringAsync());

        clock.Advance(TimeSpan.FromTicks(1));
        using var allowed = await SubmitManageVerificationAsync(client);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var page = WebUtility.HtmlDecode(await allowed.Content.ReadAsStringAsync());
        Assert.Contains("Verification email sent.", page);
        Assert.DoesNotContain("/Account/ConfirmEmail?", page);
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(2, sender.DeliveredConfirmations);
        Assert.Equal(fixture.User.Email, sender.LastConfirmationRecipient);
        Assert.Equal(fixture.User.Id, QueryHelpers.ParseQuery(new Uri(sender.LastConfirmationLink!).Query)["userId"].ToString());
        Assert.Equal(0, fixture.Updates);
    }

    [Fact]
    public async Task FailedManageEmailVerificationConsumesPublicResendReservation()
    {
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(false);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = await SignInForManageEmailAsync(app, fixture);
        fixture.User.EmailConfirmed = false;

        using var failed = await SubmitManageVerificationAsync(client);
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        var page = await failed.Content.ReadAsStringAsync();
        Assert.Contains("Could not send the verification email. Please try again later.", page);
        Assert.DoesNotContain("Simulated delivery failure", page);
        Assert.DoesNotContain("Verification email sent.", page);
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        sender.SendSucceeds = true;
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, "STUDENT@EXAMPLE.INVALID");
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        clock.Advance(TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, fixture.User.Email!);
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(1, sender.DeliveredConfirmations);
    }

    [Fact]
    public async Task FailedSignupConsumesPublicResendReservation()
    {
        const string email = "new-student@example.invalid";
        var fixture = new AccountFixture();
        var sender = new OfflineEmailSender(false);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        using var signup = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = email,
            ["Input.UserName"] = "New_Student",
            ["Input.Password"] = AccountFixture.Password,
            ["Input.ConfirmPassword"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.OK, signup.StatusCode);
        var saved = Assert.IsType<ApplicationUser>(fixture.CreatedUser);
        Assert.False(saved.EmailConfirmed);
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        sender.SendSucceeds = true;
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, email.ToUpperInvariant());
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(0, sender.DeliveredConfirmations);

        clock.Advance(TimeSpan.FromTicks(1));
        await AssertNeutralResendAsync(client, email);
        Assert.Equal(2, sender.Attempts);
        Assert.Equal(1, sender.DeliveredConfirmations);
        Assert.Equal(saved.Id, QueryHelpers.ParseQuery(new Uri(sender.LastConfirmationLink!).Query)["userId"].ToString());
    }

    [Theory]
    [InlineData("/Account/ResendEmailConfirmation", "resend-email-confirmation", "Could not request a confirmation link right now. Please try again later.")]
    [InlineData("/Account/ForgotPassword", "forgot-password", "Could not request a password reset link right now. Please try again later.")]
    public async Task PublicEmailRequestsReturnTheSameSafeFeedbackDuringLookupFailure(
        string path, string handler, string expected)
    {
        var fixture = new AccountFixture { FailLookup = true };
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        foreach (var email in new[] { "student@example.invalid", "missing@example.invalid" })
        {
            using var response = await PostEmailAsync(client, path, handler, email);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadAsStringAsync();
            Assert.Contains(expected, page);
            Assert.DoesNotContain(AccountFixture.LookupDiagnostic, page);
        }

        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, sender.ResetAttempts);
    }

    [Theory]
    [InlineData("missing@example.invalid", false, true, 0)]
    [InlineData("student@example.invalid", false, true, 0)]
    [InlineData("STUDENT@EXAMPLE.INVALID", true, true, 1)]
    [InlineData("student@example.invalid", true, false, 1)]
    public async Task ForgotPasswordUsesTheSameAcknowledgementRegardlessOfAccountOrDelivery(
        string email, bool confirmed, bool deliverySucceeds, int expectedAttempts)
    {
        const string acknowledgement = "/Account/ForgotPasswordConfirmation";
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = confirmed;
        var sender = new OfflineEmailSender(deliverySucceeds);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var response = await PostEmailAsync(client, "/Account/ForgotPassword", "forgot-password", email);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(acknowledgement, response.Headers.Location?.AbsolutePath);
        var page = await client.GetStringAsync(acknowledgement);
        Assert.Contains("If your account can be recovered, check your email for a password reset link.", page);
        Assert.DoesNotContain("/Account/ResetPassword?", page);
        Assert.Equal(expectedAttempts, sender.ResetAttempts);
        Assert.Equal(0, sender.Attempts);
        if (expectedAttempts > 0)
        {
            Assert.Equal(fixture.User.Email, sender.LastResetRecipient);
            Assert.Contains("/Account/ResetPassword?code=", sender.LastResetLink);
        }
    }

    [Theory]
    [InlineData("missing@example.invalid", true, false, false, false)]
    [InlineData("Student_1", true, false, false, false)]
    [InlineData("student@example.invalid", false, false, false, false)]
    [InlineData("student@example.invalid", true, true, false, false)]
    [InlineData("student@example.invalid", true, false, true, false)]
    [InlineData("STUDENT@EXAMPLE.INVALID", true, false, false, true)]
    public async Task PasswordLoginUsesEmailAndReturnsSafeFeedback(
        string email, bool confirmed, bool wrongPassword, bool failLookup, bool signsIn)
    {
        var fixture = new AccountFixture { FailLookup = failLookup };
        fixture.User.EmailConfirmed = confirmed;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        var loginPage = await client.GetStringAsync("/Account/Login");
        Assert.Contains("href=\"Account/ResendEmailConfirmation\"", loginPage);
        Assert.Contains("href=\"Account/ForgotPassword\"", loginPage);

        using var response = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login",
            ["Input.Email"] = email,
            ["Input.Password"] = wrongPassword ? "Wrong.Test-Password1" : AccountFixture.Password,
        });

        var cookieName = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
        var hasApplicationCookie = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(value => SetCookieHeaderValue.Parse(value).Name.Value == cookieName);
        Assert.Equal(signsIn ? HttpStatusCode.Redirect : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(signsIn, hasApplicationCookie);
        if (signsIn)
        {
            return;
        }

        var page = await response.Content.ReadAsStringAsync();
        var expected = failLookup ? "Could not sign in right now. Please try again later."
            : email == fixture.User.UserName ? "not a valid e-mail address" : "Invalid login attempt.";
        Assert.Contains(expected, page);
        if (failLookup)
        {
            Assert.Contains("class=\"alert alert-danger\" role=\"alert\"", page);
        }

        Assert.DoesNotContain(AccountFixture.LookupDiagnostic, page);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("invalid")]
    [InlineData("expired")]
    [InlineData("unknown-account")]
    public async Task PasswordResetRejectsUnusableLinksWithTheSameFeedback(string linkState)
    {
        const string invalid = "/Account/InvalidPasswordReset";
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        var path = linkState switch
        {
            "missing" => "/Account/ResetPassword",
            "malformed" => "/Account/ResetPassword?code=%25",
            _ => await CreateResetPathAsync(app, fixture, linkState),
        };
        using var response = linkState is "missing" or "malformed"
            ? await client.GetAsync(path)
            : await SubmitResetAsync(client, path,
                linkState == "unknown-account" ? "missing@example.invalid" : "student@example.invalid",
                "New.Test-Password2");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(invalid, response.Headers.Location?.AbsolutePath);
        Assert.Contains("The password reset link is invalid.", await client.GetStringAsync(invalid));
        Assert.Equal(0, fixture.Updates);
        Assert.Null(fixture.User.PasswordHash);
    }

    [Theory]
    [InlineData("weak-password", false)]
    [InlineData("New.Test-Password2", true)]
    public async Task ValidPasswordResetShowsSuccessOnlyAfterTheStoreUpdates(string password, bool accepted)
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        var path = await CreateResetPathAsync(app, fixture, "valid");

        using var response = await SubmitResetAsync(client, path, "student@example.invalid", password);

        if (accepted)
        {
            const string success = "/Account/ResetPasswordConfirmation";
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(success, response.Headers.Location?.AbsolutePath);
            Assert.Contains("Your password has been reset.", await client.GetStringAsync(success));
            Assert.Equal(1, fixture.Updates);
            using var scope = app.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True(await users.CheckPasswordAsync(fixture.User, password));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains("Passwords must have", page);
            Assert.False(page.Contains(password, StringComparison.Ordinal), "The response contains the rejected password.");
            Assert.Equal(0, fixture.Updates);
            Assert.Null(fixture.User.PasswordHash);
        }
    }

    [Fact]
    public async Task PasswordResetMismatchShowsValidationWithoutEchoingEitherPassword()
    {
        const string password = "New.Test-Password2";
        const string confirmation = "Different.Test-Password3";
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        var path = await CreateResetPathAsync(app, fixture, "valid");

        using var response = await SubmitResetAsync(client, path, "student@example.invalid", password, confirmation);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("The password and confirmation password do not match.", page);
        Assert.Contains("name=\"Input.Password\"", page);
        Assert.Contains("name=\"Input.ConfirmPassword\"", page);
        Assert.Equal(0, fixture.Updates);
        Assert.Null(fixture.User.PasswordHash);
        Assert.Multiple(
            () => Assert.False(page.Contains(password, StringComparison.Ordinal), "The response contains the submitted password."),
            () => Assert.False(page.Contains(confirmation, StringComparison.Ordinal), "The response contains the submitted confirmation password."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPasswordResetSaveReturnsSafeFeedback(bool storageUnavailable)
    {
        const string password = "New.Test-Password2";
        var fixture = new AccountFixture
        {
            UpdateFailure = storageUnavailable ? UpdateFailure.StorageUnavailable : UpdateFailure.Conflict,
        };
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        var path = await CreateResetPathAsync(app, fixture, "valid");

        using var response = await SubmitResetAsync(client, path, "student@example.invalid", password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Could not reset your password right now. Please try again later.", page);
        Assert.DoesNotContain("Simulated password write failure.", page);
        Assert.DoesNotContain("Your password has been reset.", page);
        Assert.False(page.Contains(password, StringComparison.Ordinal), "The response contains the submitted password.");
        Assert.Equal(0, fixture.Updates);
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("storage-outage")]
    public async Task RegisterFailureDoesNotReflectSubmittedPasswords(string scenario)
    {
        const string password = "Reg.Secret-Password1!";
        const string confirmation = "Reg.Different-Password2!";
        var fixture = new AccountFixture { FailLookup = scenario == "storage-outage" };
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var response = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = "newstudent@example.invalid",
            ["Input.UserName"] = "NewStudent_9",
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = scenario == "mismatch" ? confirmation : password,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("name=\"Input.Password\"", page);
        Assert.Contains("name=\"Input.ConfirmPassword\"", page);
        if (scenario == "mismatch")
        {
            Assert.Contains("The password and confirmation password do not match.", page);
            Assert.Contains("aria-invalid=\"true\"", page);
        }
        else
        {
            Assert.Contains("alert-danger", page);
        }

        Assert.Multiple(
            () => Assert.False(page.Contains(password, StringComparison.Ordinal), "Register failure HTML reflected Input.Password."),
            () => Assert.False(page.Contains(confirmation, StringComparison.Ordinal), "Register failure HTML reflected Input.ConfirmPassword."));
    }

    [Theory]
    [InlineData("wrong-password")]
    [InlineData("storage-outage")]
    public async Task LoginFailureDoesNotReflectSubmittedPassword(string scenario)
    {
        const string submittedPassword = "Login.Secret-Password9!";
        var fixture = new AccountFixture { FailLookup = scenario == "storage-outage" };
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var response = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login",
            ["Input.Email"] = fixture.User.Email!,
            ["Input.Password"] = submittedPassword,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("name=\"Input.Password\"", page);
        Assert.Contains(scenario == "wrong-password"
            ? "Error: Invalid login attempt."
            : "Error: Could not sign in right now. Please try again later.", page);
        Assert.False(page.Contains(submittedPassword, StringComparison.Ordinal), "Login failure HTML reflected Input.Password.");
    }

    [Theory]
    [InlineData("wrong-old-password")]
    [InlineData("mismatch")]
    public async Task ChangePasswordFailureDoesNotReflectSubmittedPasswords(string scenario)
    {
        const string oldPassword = "Old.Secret-Password1!";
        const string newPassword = "New.Secret-Password2!";
        const string confirmation = "Mismatch.Secret-Password3!";
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        using var response = await PostAsync(client, "/Account/Manage/ChangePassword", new()
        {
            ["_handler"] = "change-password",
            ["Input.OldPassword"] = oldPassword,
            ["Input.NewPassword"] = newPassword,
            ["Input.ConfirmPassword"] = scenario == "mismatch" ? confirmation : newPassword,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("name=\"Input.OldPassword\"", page);
        Assert.Contains("name=\"Input.NewPassword\"", page);
        Assert.Contains("name=\"Input.ConfirmPassword\"", page);
        Assert.Contains(scenario == "mismatch"
            ? "The new password and confirmation password do not match."
            : "Incorrect password.", page);
        Assert.Multiple(
            () => Assert.False(page.Contains(oldPassword, StringComparison.Ordinal), "ChangePassword failure HTML reflected OldPassword."),
            () => Assert.False(page.Contains(newPassword, StringComparison.Ordinal), "ChangePassword failure HTML reflected NewPassword."),
            () => Assert.False(page.Contains(confirmation, StringComparison.Ordinal), "ChangePassword failure HTML reflected ConfirmPassword."));
    }

    [Fact]
    public async Task SetPasswordFailureDoesNotReflectSubmittedPasswords()
    {
        const string newPassword = "Set.Secret-Password2!";
        const string confirmation = "Set.Mismatch-Password3!";
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        fixture.User.PasswordHash = null;
        using var response = await PostAsync(client, "/Account/Manage/SetPassword", new()
        {
            ["_handler"] = "set-password",
            ["Input.NewPassword"] = newPassword,
            ["Input.ConfirmPassword"] = confirmation,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("name=\"Input.NewPassword\"", page);
        Assert.Contains("name=\"Input.ConfirmPassword\"", page);
        Assert.Contains("The new password and confirmation password do not match.", page);
        Assert.Contains("aria-invalid=\"true\"", page);
        Assert.Multiple(
            () => Assert.False(page.Contains(newPassword, StringComparison.Ordinal), "SetPassword failure HTML reflected NewPassword."),
            () => Assert.False(page.Contains(confirmation, StringComparison.Ordinal), "SetPassword failure HTML reflected ConfirmPassword."));
    }

    [Fact]
    public async Task DeletePersonalDataFailureDoesNotReflectSubmittedPassword()
    {
        const string wrongPassword = "Delete.Secret-Password9!";
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        using var response = await PostAsync(client, "/Account/Manage/DeletePersonalData", new()
        {
            ["_handler"] = "delete-user",
            ["Input.Password"] = wrongPassword,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("name=\"Input.Password\"", page);
        Assert.Contains("Error: Incorrect password.", page);
        Assert.False(page.Contains(wrongPassword, StringComparison.Ordinal), "DeletePersonalData failure HTML reflected Input.Password.");
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("stamp-mismatch", false)]
    [InlineData("missing-user", false)]
    [InlineData("npgsql-outage", false)]
    [InlineData("db-update-outage", false)]
    public async Task RevalidatingProviderEnforcesSecurityStampAndFailsClosedOnStorageErrors(string scenario, bool expectedValid)
    {
        var fixture = new AccountFixture
        {
            FailIdLookup = scenario == "npgsql-outage",
            FailIdLookupWithDbUpdate = scenario == "db-update-outage",
        };
        var logCapture = new CapturingLoggerProvider();
        await using var app = new OfflineApp(account: fixture, loggerProvider: logCapture);
        await using var scope = app.Services.CreateAsyncScope();

        var provider = scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        Assert.Equal("IdentityRevalidatingAuthenticationStateProvider", provider.GetType().Name);

        var options = scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var userId = scenario == "missing-user" ? "unknown-user-id" : fixture.User.Id;
        var stamp = scenario == "stamp-mismatch" ? "rotated-stale-stamp" : fixture.User.SecurityStamp!;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(options.ClaimsIdentity.UserIdClaimType, userId),
            new Claim(options.ClaimsIdentity.UserNameClaimType, fixture.User.UserName!),
            new Claim(options.ClaimsIdentity.SecurityStampClaimType, stamp),
        ], IdentityConstants.ApplicationScheme));

        var validateMethod = typeof(RevalidatingServerAuthenticationStateProvider)
            .GetMethod("ValidateAuthenticationStateAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(validateMethod);

        var task = (Task<bool>)validateMethod!.Invoke(provider, [new AuthenticationState(principal), CancellationToken.None])!;
        var isValid = await task;

        Assert.Equal(expectedValid, isValid);
        if (scenario is "npgsql-outage" or "db-update-outage")
        {
            Assert.NotEmpty(logCapture.Messages);
            Assert.All(logCapture.Messages, msg =>
            {
                Assert.DoesNotContain(AccountFixture.LookupDiagnostic, msg, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Simulated", msg, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("offline.invalid", msg, StringComparison.OrdinalIgnoreCase);
            });
        }
    }

    [Fact]
    public async Task PasskeyCreationOptionsRequiresAuthenticatedSession()
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var response = await PostAsync(client, "/Account/PasskeyCreationOptions", new());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Unable to load user", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthPostEndpointsRejectCrossSiteRequestsAndScopeLogoutAndProfileToCurrentSubject()
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var sender = new OfflineEmailSender(true);
        await using var app = new OfflineApp(sender, account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        // Cross-site POSTs to protected endpoints must be rejected and leave the session intact.
        foreach (var (path, form) in new (string, Dictionary<string, string>)[]
        {
            ("/Account/Logout", new() { ["returnUrl"] = "" }),
            ("/Account/Manage/Email", new() { ["_handler"] = "change-email", ["Input.NewEmail"] = "cross@example.invalid" }),
            ("/Account/Manage/DownloadPersonalData", new()),
            ("/Account/PasskeyCreationOptions", new()),
        })
        {
            using var crossSite = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
            crossSite.Headers.Add("Origin", "https://evil.example");
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var rejected = await client.SendAsync(crossSite);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }

        // Session is still active after rejected cross-site attempts.
        using var stillSignedIn = await client.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, stillSignedIn.StatusCode);

        // Caller-supplied identifiers cannot redirect profile or email-change updates away from the authenticated subject.
        using var manageGet = await client.GetAsync($"/Account/Manage?userId=other-account-id");
        Assert.Equal(HttpStatusCode.OK, manageGet.StatusCode);
        var manageHtml = await manageGet.Content.ReadAsStringAsync();
        Assert.Contains(fixture.User.UserName!, manageHtml);
        Assert.DoesNotContain("Input.PhoneNumber", manageHtml);

        using var changeEmailAttempt = await PostAsync(client, "/Account/Manage/Email?userId=other-account-id", new()
        {
            ["_handler"] = "change-email",
            ["userId"] = "other-account-id",
            ["Input.UserId"] = "other-account-id",
            ["Input.NewEmail"] = "renamed@example.invalid",
        });
        Assert.Equal(HttpStatusCode.OK, changeEmailAttempt.StatusCode);
        Assert.Contains("Confirmation link to change email sent.", await changeEmailAttempt.Content.ReadAsStringAsync());
        Assert.Contains(fixture.User.Id, sender.LastConfirmationLink ?? "");

        // Same-origin Logout with non-local returnUrl must not throw 500 or redirect off-site, and must end the session.
        using var logout = await PostAsync(client, "/Account/Logout", new() { ["returnUrl"] = "//evil.example/steal" });
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/", logout.Headers.Location?.ToString());

        using var afterLogout = await client.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.Redirect, afterLogout.StatusCode);
        Assert.Contains("/Account/Login", afterLogout.Headers.Location?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/Account/PasskeyCreationOptions", "npgsql-outage")]
    [InlineData("/Account/PasskeyCreationOptions", "db-update-outage")]
    [InlineData("/Account/PasskeyCreationOptions", "missing-user")]
    [InlineData("/Account/Manage/DownloadPersonalData", "npgsql-outage")]
    [InlineData("/Account/Manage/DownloadPersonalData", "db-update-outage")]
    [InlineData("/Account/Manage/DownloadPersonalData", "missing-user")]
    public async Task ScopedAccountEndpointsReturn503OnStorageOutageAndSanitized404WhenUserMissing(string path, string scenario)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        fixture.FailIdLookup = scenario == "npgsql-outage";
        fixture.FailIdLookupWithDbUpdate = scenario == "db-update-outage";
        fixture.HideUserOnIdLookup = scenario == "missing-user";

        using var response = await PostAsync(client, path, new());
        var body = await response.Content.ReadAsStringAsync();

        if (scenario == "missing-user")
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("Unable to load user", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.User.Id, body, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain(AccountFixture.LookupDiagnostic, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Simulated", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("offline.invalid", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("counter", "/counter")]
    [InlineData("auth", "/auth")]
    [InlineData("", "/")]
    [InlineData(null, "/")]
    [InlineData("//evil.example/steal", "/")]
    [InlineData("/auth", "/")]
    [InlineData("\\evil", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("bad\r\nheader", "/")]
    [InlineData("café", "/")]
    [InlineData("  /evil", "/")]
    public async Task LogoutSanitizesReturnUrlAndPreservesValidRelativePaths(string? returnUrl, string expectedLocation)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });

        using var login = await PostAsync(client, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        var form = returnUrl is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["returnUrl"] = returnUrl };
        using var logout = await PostAsync(client, "/Account/Logout", form);

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal(expectedLocation, logout.Headers.Location?.ToString());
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

    private static async Task<HttpClient> SignInForManageEmailAsync(OfflineApp app, AccountFixture fixture)
    {
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var client = app.CreateClient(new() { BaseAddress = new Uri(Origin), AllowAutoRedirect = false });
        try
        {
            using var login = await PostAsync(client, "/Account/Login", new()
            {
                ["_handler"] = "login",
                ["Input.Email"] = fixture.User.Email!,
                ["Input.Password"] = AccountFixture.Password,
            });
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    [Fact]
    public async Task RegisterPageOmitsSubtitleAndResendLinkAndRendersPasswordChecklist()
    {
        await using var app = new OfflineApp();
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        var html = await client.GetStringAsync("/Account/Register");

        Assert.Contains("<h1>Register</h1>", html);
        Assert.DoesNotContain("Create a new account.", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Account/ResendEmailConfirmation", html, StringComparison.Ordinal);
        Assert.Contains("data-password-checklist", html);
        Assert.Contains("data-rule=\"length\"", html);
        Assert.Contains("data-rule=\"upper\"", html);
        Assert.Contains("data-rule=\"lower\"", html);
        Assert.Contains("data-rule=\"digit\"", html);
        Assert.Contains("data-rule=\"nonAlphanumeric\"", html);
        Assert.Contains("Components/Account/Pages/Register.", html);
    }

    [Fact]
    public async Task RegisterConfirmationSupportsOneClickResendWithCooldownAndTabSync()
    {
        var fixture = new AccountFixture();
        fixture.User.Email = "seeded@example.invalid";
        fixture.User.NormalizedEmail = "SEEDED@EXAMPLE.INVALID";
        fixture.User.UserName = "Seeded_1";
        fixture.User.NormalizedUserName = "SEEDED_1";
        var sender = new OfflineEmailSender(true);
        var clock = new TestClock();
        await using var app = new OfflineApp(sender, fixture, clock);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });

        using var registerResponse = await PostAsync(client, "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = "student@example.invalid",
            ["Input.UserName"] = "Student_1",
            ["Input.Password"] = AccountFixture.Password,
            ["Input.ConfirmPassword"] = AccountFixture.Password,
        });
        Assert.Equal(HttpStatusCode.OK, registerResponse.StatusCode);
        Assert.Equal(1, sender.Attempts);

        var confirmationHtml = await registerResponse.Content.ReadAsStringAsync();
        Assert.Contains("resend-from-confirmation", confirmationHtml);
        Assert.Matches(@"<form(?=[^>]*\bdata-enhance=""false"")(?=[^>]*\bmethod=""post"")[^>]*>", confirmationHtml);
        Assert.Contains("data-start-cooldown=\"true\"", confirmationHtml);
        Assert.Contains("data-confirmation-sync", confirmationHtml);
        Assert.Contains("Continue to Login", confirmationHtml);
        Assert.DoesNotContain("student@example.invalid", confirmationHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data-cooldown-countdown", confirmationHtml);

        var tokenMatch = Regex.Match(confirmationHtml, "name=\"ResendInput\\.Token\"[^>]*value=\"(?<val>[^\"]+)\"");
        Assert.True(tokenMatch.Success, "Expected protected ResendInput.Token hidden field on RegisterConfirmation.");
        var protectedToken = WebUtility.HtmlDecode(tokenMatch.Groups["val"].Value);

        // Within cooldown window, one-click resend still shows neutral response without sending mail
        using var rapidResend = await PostAsync(client, "/Account/RegisterConfirmation", new()
        {
            ["_handler"] = "resend-from-confirmation",
            ["ResendInput.Token"] = protectedToken,
        });
        Assert.Equal(HttpStatusCode.OK, rapidResend.StatusCode);
        Assert.Equal(1, sender.Attempts);
        var rapidHtml = await rapidResend.Content.ReadAsStringAsync();
        Assert.Contains("If your account needs confirmation, check your email for a confirmation link.", rapidHtml);

        // After 60 seconds, one-click resend delivers a second link without re-asking for email
        clock.Advance(TimeSpan.FromSeconds(60));
        using var allowedResend = await PostAsync(client, "/Account/RegisterConfirmation", new()
        {
            ["_handler"] = "resend-from-confirmation",
            ["ResendInput.Token"] = protectedToken,
        });
        Assert.Equal(HttpStatusCode.OK, allowedResend.StatusCode);
        Assert.Equal(2, sender.Attempts);
        Assert.Contains("If your account needs confirmation, check your email for a confirmation link.",
            await allowedResend.Content.ReadAsStringAsync());

        // Tampered token never leaks user state and still stays neutral
        using var tamperedResend = await PostAsync(client, "/Account/RegisterConfirmation", new()
        {
            ["_handler"] = "resend-from-confirmation",
            ["ResendInput.Token"] = "tampered-token",
        });
        Assert.Equal(HttpStatusCode.OK, tamperedResend.StatusCode);
        Assert.Equal(2, sender.Attempts);
        Assert.Contains("If your account needs confirmation, check your email for a confirmation link.",
            await tamperedResend.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ConfirmEmailIncludesContinueToLoginAndTabSyncSignal()
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(Origin) });
        string confirmPath;
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var token = await users.GenerateEmailConfirmationTokenAsync(fixture.User);
            confirmPath = QueryHelpers.AddQueryString("/Account/ConfirmEmail", new Dictionary<string, string?>
            {
                ["userId"] = fixture.User.Id,
                ["code"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token)),
            });
        }

        var body = await client.GetStringAsync(confirmPath);
        Assert.Contains("<h1>Account confirmed</h1>", body);
        Assert.Contains("href=\"Account/Login\"", body);
        Assert.Contains("Continue to Login", body);
        Assert.Contains("data-confirm-broadcast=\"true\"", body);
        Assert.Contains("Components/Account/Pages/ConfirmEmail.", body);
    }

    [Fact]
    public async Task ChangePasswordIncludesForgotPasswordLinkAndManageIndexOmitsPhoneNumber()
    {
        var fixture = new AccountFixture();
        await using var app = new OfflineApp(account: fixture);
        using var client = await SignInForManageEmailAsync(app, fixture);

        var changePasswordHtml = await client.GetStringAsync("/Account/Manage/ChangePassword");
        Assert.Contains("href=\"Account/ForgotPassword\"", changePasswordHtml);
        Assert.Contains("Forgot your password?", changePasswordHtml);

        var profileHtml = await client.GetStringAsync("/Account/Manage");
        Assert.Contains(fixture.User.UserName!, profileHtml);
        Assert.DoesNotContain("Phone number", profileHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Input.PhoneNumber", profileHtml, StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> SubmitManageVerificationAsync(HttpClient client) =>
        PostAsync(client, "/Account/Manage/Email", new()
        {
            ["_handler"] = "send-verification",
            ["Input.NewEmail"] = "known@example.invalid",
            ["userId"] = KnownUser.Id,
        });

    private static async Task AssertNeutralResendAsync(HttpClient client, string email)
    {
        using var response = await PostEmailAsync(client, "/Account/ResendEmailConfirmation", "resend-email-confirmation", email);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("If your account needs confirmation, check your email for a confirmation link.", body);
        Assert.DoesNotContain("/Account/ConfirmEmail?", body);
    }

    private static Task<HttpResponseMessage> PostEmailAsync(HttpClient client, string path, string handler, string email) =>
        PostAsync(client, path, new() { ["_handler"] = handler, ["Input.Email"] = email });

    private static async Task<string> CreateResetPathAsync(OfflineApp app, AccountFixture fixture, string linkState)
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var token = linkState == "invalid" ? "invalid-test-token"
            : await users.GeneratePasswordResetTokenAsync(fixture.User);
        if (linkState == "expired")
        {
            app.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
                .Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        }

        return QueryHelpers.AddQueryString("/Account/ResetPassword", "code",
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(token)));
    }

    private static Task<HttpResponseMessage> SubmitResetAsync(HttpClient client, string path, string email, string password,
        string? confirmation = null) =>
        PostAsync(client, path, new()
        {
            ["_handler"] = "reset-password",
            ["Input.Email"] = email,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = confirmation ?? password,
        });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class OfflineApp(
        OfflineEmailSender? sender = null,
        AccountFixture? account = null,
        TestClock? clock = null,
        ILoggerProvider? loggerProvider = null,
        Dictionary<string, string?>? settings = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            if (loggerProvider is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(loggerProvider));
            }
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:BitSprintPostgres"] =
                        "Host=offline.invalid;Database=offline;Username=offline;Password=offline;SSL Mode=VerifyFull",
                });
                if (settings is not null)
                {
                    config.AddInMemoryCollection(settings);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IUserStore<ApplicationUser>>();
                services.AddScoped<IUserStore<ApplicationUser>>(provider =>
                    new OfflineUserStore(provider.GetRequiredService<PostgresIdentityDbContext>(), sender is not null, account));
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                }
                if (sender is not null)
                {
                    services.RemoveAll<IEmailSender<ApplicationUser>>();
                    services.AddSingleton<IEmailSender<ApplicationUser>>(sender);
                }
            });
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Messages);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                messages.Enqueue($"{category}: {formatter(state, exception)} {exception?.Message}");
            }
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
        public SignupCleanupFixture? SignupCleanup { get; init; }
        public ApplicationUser? CreatedUser { get; set; }
        public bool FailLookup { get; init; }
        public bool FailIdLookup { get; set; }
        public bool FailIdLookupWithDbUpdate { get; set; }
        public bool HideUserOnIdLookup { get; set; }
        public UpdateFailure UpdateFailure { get; init; }
        public int Updates { get; set; }
        public string? EmailChangeOutcome { get; init; }
        public bool RecoveryReadPending { get; set; }
        public int FreshRecoveryReads { get; set; }
    }

    private sealed class SignupCleanupFixture(string firstFailure)
    {
        public const string FirstId = "offline-first-fixture";
        public const string FirstAlias = "FIRST_FIXTURE";
        public List<string> Lookups { get; } = [];
        public List<OfflineUserStore> LookupStores { get; } = [];
        public List<string> Deletes { get; } = [];

        public ApplicationUser? Find(string id, ApplicationUser other, OfflineUserStore store)
        {
            Lookups.Add(id);
            LookupStores.Add(store);
            if (id != FirstId)
            {
                return other.Id == id ? other : null;
            }

            if (firstFailure == "lookup")
            {
                throw new NpgsqlException(AccountFixture.LookupDiagnostic);
            }

            return new ApplicationUser
            {
                Id = firstFailure == "id-mismatch" ? "offline-unowned-id" : FirstId,
                NormalizedUserName = firstFailure == "alias-mismatch" ? "UNOWNED_ALIAS" : FirstAlias,
            };
        }

        public Task<IdentityResult> Delete(ApplicationUser user)
        {
            Deletes.Add(user.Id);
            if (user.Id == FirstId && firstFailure == "delete-exception")
            {
                throw new NpgsqlException("Simulated PostgreSQL deletion error.");
            }

            return Task.FromResult(user.Id == FirstId && firstFailure == "delete-result"
                ? IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure())
                : IdentityResult.Success);
        }
    }

    private enum UpdateFailure
    {
        None,
        Conflict,
        StorageUnavailable,
        DatabaseUpdate,
    }

    private sealed class OfflineUserStore(PostgresIdentityDbContext context, bool allowSignup, AccountFixture? account)
        : UserStore<ApplicationUser>(context)
    {
        private ApplicationUser? trackedUser;

        public override Task<ApplicationUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default)
        {
            if (account?.FailLookup == true)
            {
                throw new NpgsqlException(AccountFixture.LookupDiagnostic);
            }

            if (normalizedEmail == "KNOWN@EXAMPLE.INVALID")
            {
                return Task.FromResult<ApplicationUser?>(KnownUser);
            }

            var user = account?.User;
            var createdUser = account?.CreatedUser;
            return Task.FromResult(normalizedEmail == user?.NormalizedEmail ? user
                : normalizedEmail == createdUser?.NormalizedEmail ? createdUser : null);
        }

        public override Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default)
        {
            if (account?.SignupCleanup is { } cleanup)
            {
                return Task.FromResult(cleanup.Find(userId, account.User, this));
            }

            if (account?.FailIdLookup == true)
            {
                throw new NpgsqlException(AccountFixture.LookupDiagnostic);
            }

            if (account?.FailIdLookupWithDbUpdate == true)
            {
                throw new Microsoft.EntityFrameworkCore.DbUpdateException(AccountFixture.LookupDiagnostic);
            }

            if (account?.HideUserOnIdLookup == true)
            {
                return Task.FromResult<ApplicationUser?>(null);
            }

            if (account?.CreatedUser?.Id == userId)
            {
                return Task.FromResult<ApplicationUser?>(account.CreatedUser);
            }

            var user = account?.User;
            if (user is null || user.Id != userId || (account!.EmailChangeOutcome is null && account.UpdateFailure == UpdateFailure.None))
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

        public override Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
            account?.SignupCleanup is { } cleanup
                ? cleanup.Delete(user)
                : throw new InvalidOperationException("Unexpected delete in an offline account test.");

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

        public override Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default)
        {
            if (account is not null)
            {
                return Task.FromResult(normalizedUserName == account.User.NormalizedUserName ? account.User
                    : normalizedUserName == account.CreatedUser?.NormalizedUserName ? account.CreatedUser : null);
            }

            return allowSignup ? Task.FromResult<ApplicationUser?>(null)
                : throw new InvalidOperationException("An invalid signup must stop before looking up the username.");
        }

        public override Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken = default)
        {
            if (!allowSignup)
            {
                throw new InvalidOperationException("This test store must never persist an account.");
            }

            if (account is not null)
            {
                account.CreatedUser = user;
            }

            return Task.FromResult(IdentityResult.Success);
        }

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

            if (account is null || user.Id != account.User.Id)
            {
                throw new InvalidOperationException("Only the seeded account fixture can be updated.");
            }

            if (account.UpdateFailure == UpdateFailure.StorageUnavailable)
            {
                throw new NpgsqlException("Simulated password write failure.");
            }

            if (account.UpdateFailure == UpdateFailure.DatabaseUpdate)
            {
                throw new Microsoft.EntityFrameworkCore.DbUpdateException("Simulated EF write failure.");
            }

            if (account.UpdateFailure == UpdateFailure.Conflict)
            {
                return Task.FromResult(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));
            }

            account.Updates++;
            return Task.FromResult(IdentityResult.Success);
        }
    }

    private sealed class OfflineEmailSender(bool sendSucceeds) : IEmailSender<ApplicationUser>
    {
        public bool SendSucceeds { get; set; } = sendSucceeds;
        public int Attempts { get; private set; }
        public int DeliveredConfirmations { get; private set; }
        public int ResetAttempts { get; private set; }
        public string? LastConfirmationRecipient { get; private set; }
        public string? LastConfirmationLink { get; private set; }
        public string? LastResetRecipient { get; private set; }
        public string? LastResetLink { get; private set; }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            Attempts++;
            LastConfirmationRecipient = email;
            if (SendSucceeds)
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
            LastResetLink = resetLink;
            return DeliveryResult();
        }

        private Task DeliveryResult() => SendSucceeds ? Task.CompletedTask
            : Task.FromException(new InvalidOperationException("Simulated delivery failure."));

        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
            throw new InvalidOperationException("Signup should not send a password reset code.");
    }
}
