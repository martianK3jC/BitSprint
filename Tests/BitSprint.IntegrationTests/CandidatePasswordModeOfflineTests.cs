using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Text.RegularExpressions;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;
using Store = BitSprint.IntegrationTests.WorkItemServiceOfflineTests.InMemoryWorkItemStore;

namespace BitSprint.IntegrationTests;

public sealed class CandidatePasswordModeOfflineTests
{
    private static readonly Uri Origin = new("https://localhost");
    private const string Password = "Offline.Test-Password1";
    private const string Register = "/Account/Register";
    private const string Login = "/Account/Login";

    [Fact]
    public async Task TemporaryRegistrationAndSignInKeepWorkspacesSeparateAndSendNoMail()
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        await using var app = CreateApp(store, sender, new OfflineCandidateKeys.MemoryRepository());
        using var a = Client(app);
        using var b = Client(app);
        using var denied = await a.PostAsync(Register, new FormUrlEncodedContent(Registration("StudentA")));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await Admit(a);
        await Admit(b);

        using var forged = await a.PostAsync(Register, new FormUrlEncodedContent(Registration("ForgedAccount")));
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);

        Assert.DoesNotContain("name=\"Input.Email\"", await a.GetStringAsync(Register));
        Assert.Contains("name=\"Input.UserName\"", await a.GetStringAsync(Login));
        Assert.DoesNotContain("name=\"Input.Email\"", await a.GetStringAsync(Login));
        var forgedEmail = Registration("StudentA");
        forgedEmail["Input.Email"] = "forged@example.invalid";
        using var enrolledA = await Submit(a, Register, forgedEmail);
        using var enrolledB = await Submit(b, Register, Registration("StudentB"));
        Assert.Equal(HttpStatusCode.Redirect, enrolledA.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, enrolledB.StatusCode);
        await AssertRegisteredSession(a, enrolledA);
        await AssertRegisteredSession(b, enrolledB);
        using var duplicate = await Submit(b, Register, Registration("studenta"));
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        using var weak = await Submit(b, Register, Registration("StudentC", "abcdef"));
        Assert.Equal(HttpStatusCode.OK, weak.StatusCode);

        await using var db = store.CreateDbContext();
        var users = await db.Users.AsNoTracking().OrderBy(user => user.UserName).ToArrayAsync();
        Assert.Equal(2, users.Length);
        Assert.All(users, user =>
        {
            Assert.False(user.EmailConfirmed);
            Assert.EndsWith("@candidate-login.invalid", user.Email);
            Assert.NotEqual(Password, user.PasswordHash);
            Assert.Equal(PasswordVerificationResult.Success, new PasswordHasher<ApplicationUser>()
                .VerifyHashedPassword(user, user.PasswordHash!, Password));
        });
        using var wrong = await SignIn(a, "StudentA", "Incorrect-password1!");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        using var signedInA = await SignIn(a, "studenta");
        using var signedInB = await SignIn(b, "StudentB");
        Assert.Equal(HttpStatusCode.Redirect, signedInA.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, signedInB.StatusCode);

        var work = new WorkItemService(store, new TestClock(), NullLogger<WorkItemService>.Instance);
        var item = await work.CreateAsync(users[0].Id, new WorkItemInput("Private candidate project", WorkItemType.Project, null, null));
        var other = await work.CreateAsync(users[1].Id, new WorkItemInput("Other candidate assignment", WorkItemType.Assignment, null, null));
        Assert.True(item.Succeeded);
        Assert.True(other.Succeeded);
        var path = $"/app/work-items/{item.Value!.Id}";
        Assert.Contains("Private candidate project", await a.GetStringAsync(path));
        var otherWorkspace = await b.GetStringAsync("/app/work-items");
        Assert.Contains("Other candidate assignment", otherWorkspace);
        Assert.DoesNotContain("Private candidate project", otherWorkspace);
        using var crossAccount = await b.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, crossAccount.StatusCode);

        using var recovery = Client(app);
        await Admit(recovery);
        using var resend = await Submit(recovery, "/Account/ResendEmailConfirmation", new()
        {
            ["_handler"] = "resend-email-confirmation", ["Input.Email"] = users[0].Email!
        });
        using var forgot = await Submit(recovery, "/Account/ForgotPassword", new()
        {
            ["_handler"] = "forgot-password", ["Input.Email"] = users[0].Email!
        });
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, forgot.StatusCode);
        Assert.EndsWith("/Account/ForgotPasswordConfirmation", forgot.Headers.Location?.OriginalString);
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, sender.ResetAttempts);
    }

    [Fact]
    public async Task TurningModeOffRejectsItsCookieAndVerifiedEmailCanRestoreTheSameWorkspace()
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        var keys = new OfflineCandidateKeys.MemoryRepository();
        await using var enabled = CreateApp(store, sender, keys);
        using var candidate = Client(enabled);
        var admission = await Admit(candidate);
        using var enrolled = await Submit(candidate, Register, Registration("TransitionTester"));
        Assert.Equal(HttpStatusCode.Redirect, enrolled.StatusCode);
        await AssertRegisteredSession(candidate, enrolled);
        var identityCookie = Cookie(enrolled, ".AspNetCore.Identity.Application");
        string userId;
        string placeholder;
        await using (var db = store.CreateDbContext())
        {
            var user = await db.Users.SingleAsync();
            userId = user.Id;
            placeholder = user.Email!;
        }

        var work = new WorkItemService(store, new TestClock(), NullLogger<WorkItemService>.Instance);
        Assert.True((await work.CreateAsync(userId, new WorkItemInput("Retained candidate workspace", WorkItemType.Project, null, null))).Succeeded);
        var cookieHeader = $"{admission}; {identityCookie}";
        using var validSession = Client(enabled);
        validSession.DefaultRequestHeaders.Add("Cookie", cookieHeader);
        Assert.Contains("Retained candidate workspace", await validSession.GetStringAsync("/app/work-items"));
        await using var disabled = CreateApp(store, sender, keys, enabled: false);
        using var oldSession = Client(disabled);
        oldSession.DefaultRequestHeaders.Add("Cookie", cookieHeader);
        using var blocked = await oldSession.GetAsync("/app");
        Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        Assert.Contains("/Account/Login", blocked.Headers.Location?.OriginalString);
        using var blockedEmail = await Submit(oldSession, Login, PasswordForm("Input.Email", placeholder));
        Assert.Equal(HttpStatusCode.OK, blockedEmail.StatusCode);

        const string verified = "verified@example.invalid";
        using (var scope = disabled.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = Assert.IsType<ApplicationUser>(await users.FindByIdAsync(userId));
            Assert.False((await users.ChangeEmailAsync(user, verified, "unverified-token")).Succeeded);
            var token = await users.GenerateChangeEmailTokenAsync(user, verified);
            Assert.True((await users.ChangeEmailAsync(user, verified, token)).Succeeded);
            Assert.Equal(userId, user.Id);
            Assert.Equal("TransitionTester", user.UserName);
            Assert.True(user.EmailConfirmed);
        }

        using var normal = Client(disabled);
        await Admit(normal);
        using var restored = await Submit(normal, Login, PasswordForm("Input.Email", verified));
        Assert.Equal(HttpStatusCode.Redirect, restored.StatusCode);
        Assert.Contains("Retained candidate workspace", await normal.GetStringAsync("/app/work-items"));
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, sender.ResetAttempts);
    }

    [Fact]
    public async Task TemporaryModeRefusesToStartWithGmailTransportEnabled()
    {
        await using var app = new OfflineApp(securitySettings: new Dictionary<string, string?>
        {
            ["CandidateAccess:Enabled"] = "true",
            ["CandidateAccess:UsernamePasswordOnly"] = "true",
            ["Gmail:CandidateTransportEnabled"] = "true",
            ["CandidateAccess:Secret"] = OfflineCandidateKeys.TesterSecret,
            ["CandidateAccess:Recipients:0"] = "verified@example.invalid"
        });
        var error = Assert.Throws<InvalidOperationException>(() => app.CreateClient());
        Assert.Contains("requires Gmail transport to be disabled", error.Message);
    }

    [Fact]
    public async Task PublicModeRegistersVisitorsAndPreservesTemporaryAccountAccess()
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        var keys = new OfflineCandidateKeys.MemoryRepository();
        await using var candidate = CreateApp(store, sender, keys);
        using (var tester = Client(candidate))
        {
            await Admit(tester);
            using var created = await Submit(tester, Register, Registration("PreviousTester"));
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        }
        string previousId;
        await using (var db = store.CreateDbContext())
        {
            previousId = (await db.Users.SingleAsync()).Id;
        }
        var work = new WorkItemService(store, new TestClock(), NullLogger<WorkItemService>.Instance);
        Assert.True((await work.CreateAsync(previousId, new WorkItemInput("Retained private project", WorkItemType.Project, null, null))).Succeeded);

        await using var launch = CreateApp(store, sender, keys, publicMode: true);
        using var visitor = Client(launch);
        var home = await visitor.GetStringAsync("/");
        Assert.Contains("href=\"/Account/Login\"", home);
        Assert.Contains("href=\"/Account/Register\"", home);
        var form = await visitor.GetStringAsync(Register);
        Assert.DoesNotContain("name=\"Input.Email\"", form);
        Assert.Contains("name=\"Input.UserName\"", form);
        using var forged = await visitor.PostAsync(Register, new FormUrlEncodedContent(Registration("ForgedPublic")));
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
        using var crossOrigin = await Submit(visitor, Register, Registration("CrossOriginPublic"), "https://foreign.example.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        using var registered = await Submit(visitor, Register, Registration("OrdinaryVisitor"));
        Assert.Equal(HttpStatusCode.Redirect, registered.StatusCode);
        await AssertRegisteredSession(visitor, registered);
        Assert.DoesNotContain("Retained private project", await visitor.GetStringAsync("/app/work-items"));

        using var returning = Client(launch);
        using var reauthenticated = await SignIn(returning, "PreviousTester");
        Assert.Equal(HttpStatusCode.Redirect, reauthenticated.StatusCode);
        Assert.Contains("Retained private project", await returning.GetStringAsync("/app/work-items"));
        await using var check = store.CreateDbContext();
        Assert.Equal(2, await check.Users.CountAsync());
        Assert.Equal(previousId, (await check.Users.SingleAsync(user => user.UserName == "PreviousTester")).Id);
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, sender.ResetAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateUsernameRegistrationShowsErrorWithoutEmailInstructions(bool publicMode)
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        await using var app = CreateApp(store, sender, new OfflineCandidateKeys.MemoryRepository(), publicMode: publicMode);
        using var original = Client(app);
        using var duplicate = Client(app);
        if (!publicMode)
        {
            await Admit(original);
            await Admit(duplicate);
        }
        using var registered = await Submit(original, Register, Registration("ExistingStudent"));
        await AssertRegisteredSession(original, registered);
        using var rejected = await Submit(duplicate, Register, Registration("existingstudent"));
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var html = await rejected.Content.ReadAsStringAsync();
        Assert.Contains("class=\"alert alert-danger\"", html);
        Assert.Contains("Try a different username, or log in if you already have an account.", html);
        Assert.DoesNotContain("confirmation email", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)href\s*=\s*""/?Account/ResendEmailConfirmation\b", html);
        await using var db = store.CreateDbContext();
        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(0, sender.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsernamePasswordModeHidesUnusedAccountNavigation(bool publicMode)
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        await using var app = CreateApp(store, sender, new OfflineCandidateKeys.MemoryRepository(), publicMode: publicMode);
        using var visitor = Client(app);
        if (!publicMode)
            await Admit(visitor);
        var registrationPage = await visitor.GetStringAsync(Register);
        Assert.Contains("class=\"site-footer\"", registrationPage);
        Assert.DoesNotContain("href=\"app/work-items\"", registrationPage);
        Assert.DoesNotMatch(@"<a[^>]*>\s*(?:<span[^>]*></span>\s*)?Home\s*</a>", registrationPage);
        using var registered = await Submit(visitor, Register, Registration("NavigationStudent"));
        await AssertRegisteredSession(visitor, registered);
        var profile = await visitor.GetStringAsync("/Account/Manage");
        Assert.Contains("class=\"account-appbar\"", profile);
        Assert.Contains("class=\"shell-username\"", profile);
        Assert.Contains("href=\"app\"", profile);
        Assert.Contains("href=\"app/work-items\"", profile);
        Assert.Contains("class=\"site-footer\"", profile);
        Assert.Contains("href=\"/privacy\"", profile);
        Assert.Contains("href=\"/terms\"", profile);
        Assert.Contains("href=\"Account/Manage/ChangePassword\"", profile);
        Assert.Contains("href=\"Account/Manage/PersonalData\"", profile);
        Assert.DoesNotContain("href=\"Account/Manage/Email\"", profile);
        Assert.DoesNotContain("href=\"Account/Manage/TwoFactorAuthentication\"", profile);
        Assert.DoesNotContain("href=\"Account/Manage/Passkeys\"", profile);
        Assert.DoesNotContain("href=\"Account/Manage/ExternalLogins\"", profile);
        Assert.Equal(0, sender.Attempts);
    }

    [Theory]
    [InlineData("/account/REGISTER/", 20)]
    [InlineData("/Account/Login", 60)]
    public async Task PublicPasswordPostsAreRateLimitedBeforeAccountWork(string path, int permitLimit)
    {
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        await using var launch = CreateApp(store, sender, new OfflineCandidateKeys.MemoryRepository(), publicMode: true);
        using var visitor = Client(launch);
        for (var attempt = 0; attempt < permitLimit; attempt++)
        {
            var fields = path.Contains("register", StringComparison.OrdinalIgnoreCase)
                ? Registration("ForgedPublic") : PasswordForm("Input.UserName", "UnknownPublic");
            using var rejected = await visitor.PostAsync(path, new FormUrlEncodedContent(fields));
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        }

        using var limited = await visitor.PostAsync(path, new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter?.Delta);
        await using var db = store.CreateDbContext();
        Assert.Empty(db.Users);
    }

    [RegistrationBrowserFact]
    public async Task PublicRegistrationAutomaticallySignsInThroughChromium()
    {
        const string host = "release.example.invalid";
        await using var store = await Store.CreateAsync();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        await using var app = CreateApp(store, sender, new OfflineCandidateKeys.MemoryRepository(),
            publicMode: true, publicOrigin: $"https://{host}")
            .WithWebHostBuilder(builder => builder.UseStaticWebAssets());
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        using var client = app.CreateClient();
        var root = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var browser = new ProcessStartInfo("node") { RedirectStandardError = true };
        browser.ArgumentList.Add(Path.Combine(root, "Tests", "BitSprint.IntegrationTests", "PublicLaunchBrowser.cjs"));
        browser.ArgumentList.Add(client.BaseAddress!.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        browser.ArgumentList.Add("registration-only");
        using var process = Process.Start(browser)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        Assert.True(process.ExitCode == 0, await errors);
        await using var db = store.CreateDbContext();
        Assert.Equal(2, await db.Users.CountAsync());
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(0, sender.ResetAttempts);
    }

    private sealed class RegistrationBrowserFactAttribute : FactAttribute
    {
        public RegistrationBrowserFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE")))
                Skip = "Set BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE to run Chromium.";
        }
    }

    private static WebApplicationFactory<Program> CreateApp(Store store, OfflineEmailSender sender,
        OfflineCandidateKeys.MemoryRepository keys, bool enabled = true, bool publicMode = false, string publicOrigin = "https://localhost") => new OfflineApp(sender: sender,
        publicOrigin: publicOrigin,
        securitySettings: new Dictionary<string, string?>
        {
            ["CandidateAccess:Enabled"] = publicMode ? "false" : "true",
            ["CandidateAccess:UsernamePasswordOnly"] = enabled ? "true" : "false",
            ["ProductionAccounts:PublicUsernamePasswordEnabled"] = publicMode ? "true" : "false",
            ["CandidateAccess:Secret"] = OfflineCandidateKeys.TesterSecret,
            ["CandidateAccess:Recipients:0"] = "verified@example.invalid"
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<PostgresIdentityDbContext>();
            services.AddScoped(_ => store.CreateDbContext());
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton<IDbContextFactory<PostgresIdentityDbContext>>(store);
            services.RemoveAll<IUserStore<ApplicationUser>>();
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<PostgresIdentityDbContext>();
            if (publicMode)
            {
                OfflineCandidateKeys.Configure(services, keys);
            }
            else
            {
                services.PostConfigure<KeyManagementOptions>(options => options.XmlRepository = keys);
            }
        }));

    private static async Task AssertRegisteredSession(HttpClient client, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var destination = new Uri(Origin, response.Headers.Location!);
        Assert.Equal("/app?registered=true", destination.PathAndQuery);
        Assert.NotEmpty(Cookie(response, ".AspNetCore.Identity.Application"));
        using var dashboard = await client.GetAsync(destination);
        Assert.Equal(HttpStatusCode.OK, dashboard.StatusCode);
        Assert.Contains("Account created successfully.", await dashboard.Content.ReadAsStringAsync());
    }

    private static HttpClient Client(WebApplicationFactory<Program> app) =>
        app.CreateClient(new() { BaseAddress = Origin, AllowAutoRedirect = false });

    private static async Task<string> Admit(HttpClient client)
    {
        using var response = await Submit(client, "/_candidate/access", new() { ["code"] = OfflineCandidateKeys.TesterSecret });
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        return Cookie(response, "__Host-BitSprint.Candidate");
    }

    private static string Cookie(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith(name + "=", StringComparison.Ordinal)).Split(';')[0];

    private static Dictionary<string, string> Registration(string userName, string password = Password) => new()
    {
        ["_handler"] = "register", ["Input.UserName"] = userName,
        ["Input.Password"] = password, ["Input.ConfirmPassword"] = password
    };

    private static Dictionary<string, string> PasswordForm(string field, string value, string password = Password) => new()
    {
        ["_handler"] = "login", [field] = value, ["Input.Password"] = password
    };

    private static Task<HttpResponseMessage> SignIn(HttpClient client, string userName, string password = Password) =>
        Submit(client, Login, PasswordForm("Input.UserName", userName, password));

    private static async Task<HttpResponseMessage> Submit(HttpClient client, string path, Dictionary<string, string> fields, string? origin = null)
    {
        var html = await client.GetStringAsync(path);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        if (token.Success)
        {
            fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("Origin", origin ?? Origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }
}
