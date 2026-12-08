using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using BitSprint.Components.Account;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Net;
using BitSprint.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;

namespace BitSprint.IntegrationTests;

public sealed class ProductionSecurityOfflineTests
{
    private const string Origin = "https://localhost";
    private const string Allowed = "approved@example.invalid";

    private static Dictionary<string, string?> CandidateSettings() => new()
    {
        ["CandidateAccess:Enabled"] = "true",
        ["CandidateAccess:Secret"] = OfflineCandidateKeys.TesterSecret,
        ["CandidateAccess:Recipients:0"] = Allowed
    };

    [Fact]
    public async Task ProductionRegistrationIsClosedBeforeAccountCreation()
    {
        var account = new AccountFixture();
        await using var app = new OfflineApp(sender: new OfflineEmailSender(sendSucceeds: true), account: account, securitySettings: new Dictionary<string, string?>());
        using var client = Client(app);
        using var get = await client.GetAsync("/Account/Register");
        using var post = await Post(client, "/Account/Register", Registration(Allowed));
        Assert.Equal(0, account.Creates);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task CandidateDeniesAnonymousAccountAndBlazorRequests()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        using var login = await client.GetAsync("/Account/Login");
        using var negotiate = await Post(client, "/_blazor/negotiate?negotiateVersion=1", []);
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, negotiate.StatusCode);
    }

    [Theory]
    [InlineData("/", "Student Work &amp; Milestone Tracker")]
    [InlineData("/privacy", "Privacy Policy")]
    [InlineData("/terms", "Terms of Service")]
    public async Task PublicInformationAllowsAnonymousReadRequests(string path, string title)
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(title, body);
        Assert.Contains("class=\"site-footer\"", body);
        Assert.Contains("href=\"/privacy\"", body);
        Assert.Contains("href=\"/terms\"", body);
        Assert.DoesNotContain("_framework/", body);
        Assert.DoesNotContain("/Account/Register", body);
        Assert.False(response.Headers.Contains("Set-Cookie"));

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicLaunchNoticeHidesAccountNavigationWithoutValidAdmission(bool invalidCookie)
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        if (invalidCookie)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"{CandidateAccessGate.Cookie}=invalid-proof");
        }

        using var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("BitSprint is under development.", body);
        Assert.DoesNotContain("/Account/Login", body);
        Assert.DoesNotContain("/Account/Register", body);
        Assert.DoesNotContain("Sign In", body);
        Assert.DoesNotContain("Create Account", body);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicLaunchNoticeLeavesNormalNavigationForAdmittedOrUnrestrictedVisitors(bool candidateEnabled)
    {
        var settings = CandidateSettings();
        settings["CandidateAccess:Enabled"] = candidateEnabled ? "true" : "false";
        settings["PublicInformation:GoogleSiteVerification"] = "synthetic-launch-verification";
        await using var app = new OfflineApp(securitySettings: settings);
        using var client = Client(app);
        if (candidateEnabled)
        {
            using var admitted = await Post(client, CandidateAccessGate.Path, new()
            {
                ["code"] = OfflineCandidateKeys.TesterSecret,
                ["__RequestVerificationToken"] = await AccessToken(client)
            });
            Assert.Equal(HttpStatusCode.SeeOther, admitted.StatusCode);
        }

        var home = await client.GetStringAsync("/");
        Assert.DoesNotContain("BitSprint is under development.", home);
        Assert.Contains("href=\"/Account/Login\"", home);
        Assert.Contains("href=\"/Account/Register\"", home);
        Assert.Contains("Create Account", home);
        Assert.Contains("content=\"synthetic-launch-verification\"", home);
    }

    [Fact]
    public async Task PublicInformationExposesOnlyTheConfiguredVerificationTagOnTheHomePage()
    {
        var settings = CandidateSettings();
        settings["PublicInformation:GoogleSiteVerification"] = "synthetic-verification-value";
        await using var app = new OfflineApp(securitySettings: settings);
        using var client = Client(app);
        var home = await client.GetStringAsync("/");
        var privacy = await client.GetStringAsync("/privacy");
        Assert.Matches("<head>[\\s\\S]*<meta name=\"google-site-verification\" content=\"synthetic-verification-value\"[^>]*>[\\s\\S]*</head>", home);
        Assert.DoesNotContain("google-site-verification", privacy);
    }

    [Fact]
    public async Task PublicInformationDoesNotOpenProtectedPathsOrAllowWritesAndUpgrades()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        foreach (var path in new[] { "/Account/Login", "/Account/Register", "/Account/Manage", "/app", "/_blazor", "/_framework/blazor.web.js", "/privacy/extra", "/terms/extra" })
        {
            using var denied = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        foreach (var path in new[] { "/", "/privacy", "/terms", "/Account/Login", "/Account/Register", "/_blazor/negotiate?negotiateVersion=1" })
        {
            using var denied = await client.PostAsync(path, new FormUrlEncodedContent([]));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        foreach (var path in new[] { "/_blazor", "/privacy" })
        {
            using var upgrade = new HttpRequestMessage(HttpMethod.Get, path);
            upgrade.Headers.Add("Connection", "Upgrade");
            upgrade.Headers.Add("Upgrade", "websocket");
            using var denied = await client.SendAsync(upgrade);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
    }

    [Fact]
    public async Task PublicInformationDoesNotBypassTheProductionHostOrSchemeChecks()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var untrustedHttp = Client(app, "http://localhost");
        using var wrongHost = Client(app, "https://wrong.example.invalid");
        foreach (var path in new[] { "/", "/privacy", "/terms" })
        {
            using var http = await untrustedHttp.GetAsync(path);
            using var host = await wrongHost.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, http.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, host.StatusCode);
        }
    }

    [OfflineFirefoxFact]
    public async Task FirefoxAdmitsSameOriginTesterAndRejectsInvalidOrCrossOriginPosts()
    {
        const string host = "candidate.example.invalid";
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        await using var app = new OfflineApp(publicOrigin: $"https://{host}", securitySettings: CandidateSettings());
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        using var client = app.CreateClient();
        var root = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var browser = new ProcessStartInfo("node") { RedirectStandardError = true };
        browser.ArgumentList.Add(Path.Combine(root, "Tests", "BitSprint.IntegrationTests", "CandidateAccessOffline.cjs"));
        browser.ArgumentList.Add(host);
        browser.ArgumentList.Add(client.BaseAddress!.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        browser.Environment["BITSPRINT_OFFLINE_CANDIDATE_CODE"] = OfflineCandidateKeys.TesterSecret;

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
            {
                process.Kill(entireProcessTree: true);
            }
        }

        Assert.True(process.ExitCode == 0, await errors);
    }

    [Fact]
    public async Task CandidateRejectsUnapprovedMailboxBeforeOAuth()
    {
        using var transport = new CountingTransport();
        await using var app = new OfflineApp(gmailTransport: transport, securitySettings: CandidateSettings());
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendConfirmationLinkAsync(new ApplicationUser(),
                "approved+alias@example.invalid", Origin + "/Account/ConfirmEmail?code=synthetic"));
        }
        Assert.Equal(0, transport.Requests);
        await sender.SendConfirmationLinkAsync(new ApplicationUser(),
            "APPROVED@example.invalid", Origin + "/Account/ConfirmEmail?code=synthetic");
        Assert.Equal(2, transport.Requests);
    }

    [Fact]
    public async Task ProductionRequiresSecureIdentityAndAntiforgeryCookies()
    {
        await using var app = new OfflineApp(securitySettings: new Dictionary<string, string?>());
        var cookies = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        foreach (var scheme in new[] { IdentityConstants.ApplicationScheme, IdentityConstants.ExternalScheme,
                     IdentityConstants.TwoFactorRememberMeScheme, IdentityConstants.TwoFactorUserIdScheme })
            Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, cookies.Get(scheme).Cookie.SecurePolicy);

        var antiforgery = app.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        Assert.Equal(CookieSecurePolicy.Always, antiforgery.Cookie.SecurePolicy);
        var components = app.Services.GetRequiredService<IOptions<RazorComponentsServiceOptions>>().Value;
        Assert.Equal(CookieSecurePolicy.Always, components.TempDataCookie.SecurePolicy);
    }

    [Fact]
    public async Task PlainHttpCannotDeclareItselfHttps()
    {
        await using var app = new OfflineApp(securitySettings: new Dictionary<string, string?>());
        using var client = Client(app, "http://localhost");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CandidateHasStableDataProtectionName()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        Assert.Equal("BitSprint.Production.Candidate",
            app.Services.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator);
    }

    [Fact]
    public async Task TesterAdmissionRequiresOriginAndAntiforgeryAndIssuesSecureCookie()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        using var noToken = await Post(client, CandidateAccessGate.Path, new() { ["code"] = OfflineCandidateKeys.TesterSecret });
        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);

        var token = await AccessToken(client);
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["code"] = OfflineCandidateKeys.TesterSecret
        };
        using var crossOrigin = await Post(client, CandidateAccessGate.Path, form, "https://other.example.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);

        using var admitted = await Post(client, CandidateAccessGate.Path, form);
        Assert.Equal(HttpStatusCode.SeeOther, admitted.StatusCode);
        Assert.Equal("/", admitted.Headers.Location!.OriginalString);
        var cookie = Assert.Single(admitted.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(CandidateAccessGate.Cookie + "=", cookie, StringComparison.Ordinal);
        Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OfflineCandidateKeys.TesterSecret, cookie, StringComparison.Ordinal);

        using var login = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var negotiation = await Post(client, "/_blazor/negotiate?negotiateVersion=1", []);
        Assert.Equal(HttpStatusCode.OK, negotiation.StatusCode);
    }

    [Fact]
    public async Task CandidateRejectsUnapprovedSignupBeforeAnyWrite()
    {
        var account = new AccountFixture();
        var sender = new OfflineEmailSender(sendSucceeds: true);
        await using var app = new OfflineApp(sender: sender, account: account, securitySettings: CandidateSettings());
        using var client = Client(app);
        using var admitted = await Post(client, CandidateAccessGate.Path, new()
        {
            ["code"] = OfflineCandidateKeys.TesterSecret,
            ["__RequestVerificationToken"] = await AccessToken(client)
        });
        Assert.Equal(HttpStatusCode.SeeOther, admitted.StatusCode);

        using var rejected = await Post(client, "/Account/Register", Registration("denied@example.invalid"));
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("Could not register with those details", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(0, account.Creates);
        using var accepted = await Post(client, "/Account/Register", Registration(Allowed));
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal(1, account.Creates);
        Assert.Equal(Allowed, account.CreatedUser!.Email);
    }

    [Fact]
    public async Task GateLimitsFailedAttemptsAndHealthHasNoAccountSideEffects()
    {
        await using var app = new OfflineApp(securitySettings: CandidateSettings());
        using var client = Client(app);
        using var health = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.NoContent, health.StatusCode);
        Assert.Empty(await health.Content.ReadAsByteArrayAsync());
        Assert.False(health.Headers.Contains("Set-Cookie"));

        var token = await AccessToken(client);
        var form = new Dictionary<string, string> { ["code"] = "wrong", ["__RequestVerificationToken"] = token };
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var rejected = await Post(client, CandidateAccessGate.Path, form);
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        }
        using var throttled = await Post(client, CandidateAccessGate.Path, form);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Theory]
    [InlineData("192.0.2.10", "https", 200)]
    [InlineData("192.0.2.11", "https", 400)]
    [InlineData("192.0.2.10", "http", 400)]
    [InlineData("192.0.2.10", null, 400)]
    public async Task OnlyVerifiedProxyCanForwardHttps(string peer, string? scheme, int status)
    {
        var settings = CandidateSettings();
        settings["ProductionHosting:HttpsMode"] = "TrustedProxy";
        settings["ProductionHosting:TrustedProxies:0"] = "192.0.2.10";
        const string host = "bitsprint.example.invalid";
        await using var app = new OfflineApp(securitySettings: settings, publicOrigin: "https://" + host);
        var response = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            context.Request.Method = "GET";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString(host);
            context.Request.Path = CandidateAccessGate.Path;
            context.Request.Headers["X-Forwarded-Host"] = "other.example.invalid";
            if (scheme is not null) context.Request.Headers["X-Forwarded-Proto"] = scheme;
        });
        Assert.Equal(status, response.Response.StatusCode);
        if (status == 200)
        {
            Assert.True(response.Response.Headers.ContainsKey("Strict-Transport-Security"));
            Assert.Contains("; secure", response.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("EdgeOnly", "explicit, consistent HTTPS")]
    [InlineData("TrustedProxy", "explicit, consistent HTTPS")]
    [InlineData("Direct", "encrypted durable Identity key ring")]
    public async Task InvalidOrIncompleteCandidateConfigStopsStartup(string mode, string message)
    {
        var settings = CandidateSettings();
        settings["ProductionHosting:HttpsMode"] = mode;
        await using var app = new OfflineApp(securitySettings: settings, useOfflineKeyRing: false);
        var failure = Assert.Throws<InvalidOperationException>(() => Client(app));
        Assert.Contains(message, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CandidateAccess:Secret", "tester secret")]
    [InlineData("CandidateAccess:Recipients:0", "approved recipient")]
    public async Task CandidateRequiresTesterSecretAndRecipients(string setting, string message)
    {
        var settings = CandidateSettings();
        settings.Remove(setting);
        await using var app = new OfflineApp(securitySettings: settings, useOfflineKeyRing: false);
        var failure = Assert.Throws<InvalidOperationException>(() => Client(app));
        Assert.Contains(message, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CertificateEncryptedKeysCanBeReadAfterReplacementAndRotation()
    {
        var repository = new OfflineCandidateKeys.MemoryRepository();
        var first = OfflineCandidateKeys.CreateCertificate();
        var second = OfflineCandidateKeys.CreateCertificate();
        using var original = KeyServices(repository, first);
        var token = original.GetRequiredService<IDataProtectionProvider>().CreateProtector("offline-token").Protect("synthetic");
        var xml = Assert.Single(repository.GetAllElements());
        Assert.Contains("encryptedSecret", xml.ToString(), StringComparison.Ordinal);
        Assert.Contains("EncryptedKey", xml.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("<masterKey", xml.ToString(), StringComparison.Ordinal);

        using var replacement = KeyServices(repository, second, first);
        var protector = replacement.GetRequiredService<IDataProtectionProvider>().CreateProtector("offline-token");
        Assert.Equal("synthetic", protector.Unprotect(token));
        replacement.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30));
        Assert.Equal(2, repository.GetAllElements().Count);
        Assert.All(repository.GetAllElements(), entry => Assert.Contains("encryptedSecret", entry.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void KeyContextMapsOnlyTheIsolatedPostgresTable()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_ => NpgsqlDataSource.Create("Host=offline.invalid;Database=offline;Username=offline;Password=synthetic;SSL Mode=VerifyFull"));
        OfflineCandidateKeys.Configure(services, new OfflineCandidateKeys.MemoryRepository());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IdentityKeyDbContext>();
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", context.Database.ProviderName);
        var key = Assert.Single(context.Model.GetEntityTypes());
        Assert.Equal(typeof(DataProtectionKey), key.ClrType);
        Assert.Equal("bitsprint_keyring", key.GetSchema());
        Assert.Equal("IdentityKeys", key.GetTableName());
    }

    private static ServiceProvider KeyServices(OfflineCandidateKeys.MemoryRepository repository, string current,
        string? previous = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        OfflineCandidateKeys.Configure(services, repository, current, previous);
        services.Configure<DataProtectionOptions>(options => options.ApplicationDiscriminator = "BitSprint.Production.Candidate");
        return services.BuildServiceProvider();
    }

    private static async Task<string> AccessToken(HttpClient client)
    {
        var body = await client.GetStringAsync(CandidateAccessGate.Path);
        var token = Regex.Match(body, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(token.Success, "Expected antiforgery form token.");
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static HttpClient Client(OfflineApp app, string origin = Origin) =>
        app.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false });

    private static Dictionary<string, string> Registration(string address) => new()
    {
        ["_handler"] = "register",
        ["Input.Email"] = address,
        ["Input.UserName"] = "Approved_Student",
        ["Input.Password"] = AccountFixture.Password,
        ["Input.ConfirmPassword"] = AccountFixture.Password
    };

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, Dictionary<string, string> form,
        string origin = Origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class OfflineFirefoxFactAttribute : FactAttribute
    {
        public OfflineFirefoxFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE")))
            {
                Skip = "Set BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE to the local Playwright module and install Firefox.";
            }
        }
    }

    private sealed class CountingTransport : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var content = request.RequestUri!.Host == "oauth2.googleapis.com"
                ? """{"access_token":"synthetic","expires_in":3600}"""
                : """{"id":"synthetic"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
}
