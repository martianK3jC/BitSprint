using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Xunit;
using Xunit.Abstractions;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;

namespace BitSprint.IntegrationTests;

public sealed class ProductionAccountLoggingReviewTests(ITestOutputHelper output)
{
    private const string PublicOrigin = "https://bitsprint.example.invalid";
    private const string NewAddress = "review-new@example.invalid";
    private const string Replacement = "review-replacement@example.invalid";
    private const string Diagnostic = "synthetic-review-provider-diagnostic";

    // F-006: full account POST, production DI, offline Identity and fake Gmail.
    // A provider error deliberately includes the actual synthetic MIME link and recipient.
    [Theory]
    [InlineData("register", false)]
    [InlineData("register", true)]
    [InlineData("resend", false)]
    [InlineData("resend", true)]
    [InlineData("resend-confirmation", false)]
    [InlineData("resend-confirmation", true)]
    [InlineData("recovery", false)]
    [InlineData("recovery", true)]
    [InlineData("replacement", false)]
    [InlineData("replacement", true)]
    [InlineData("verification", false)]
    [InlineData("verification", true)]
    public async Task ReviewBatch3_AccountRequestDoesNotLogProviderSecretsOrActionableLinks(string flow, bool throwTransport)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = flow is "recovery" or "replacement" or "verification";
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        using var logs = new AllCategoryLogger();
        using var provider = new PrivacyProvider(throwTransport);
        await using var app = new OfflineApp(account: fixture, loggerProvider: logs,
            gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        var email = fixture.User.Email!;
        if (flow is "replacement" or "verification")
        {
            using var login = await Post(client, "/Account/Login", new()
            {
                ["_handler"] = "login", ["Input.Email"] = email, ["Input.Password"] = AccountFixture.Password
            });
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.True(HasApplicationCookie(app, login));
            if (flow == "verification") fixture.User.EmailConfirmed = false;
        }

        string path;
        Dictionary<string, string> form;
        string feedback;
        switch (flow)
        {
            case "register":
                path = "/Account/Register";
                form = new() { ["_handler"] = "register", ["Input.Email"] = NewAddress,
                    ["Input.UserName"] = "Review_Student", ["Input.Password"] = AccountFixture.Password,
                    ["Input.ConfirmPassword"] = AccountFixture.Password };
                feedback = "We couldn't send a confirmation link. Use Resend email confirmation to try again.";
                break;
            case "resend":
                path = "/Account/ResendEmailConfirmation";
                form = new() { ["_handler"] = "resend-email-confirmation", ["Input.Email"] = email };
                feedback = "If your account needs confirmation, check your email for a confirmation link.";
                break;
            case "resend-confirmation":
                path = "/Account/RegisterConfirmation";
                var token = app.Services.GetRequiredService<IDataProtectionProvider>()
                    .CreateProtector("BitSprint.RegisterConfirmationResend.v1").ToTimeLimitedDataProtector()
                    .Protect(fixture.User.Id, TimeSpan.FromMinutes(30));
                form = new() { ["_handler"] = "resend-from-confirmation", ["ResendInput.Token"] = token };
                feedback = "If your account needs confirmation, check your email for a confirmation link.";
                break;
            case "recovery":
                path = "/Account/ForgotPassword";
                form = new() { ["_handler"] = "forgot-password", ["Input.Email"] = email };
                feedback = "If your account can be recovered, check your email for a password reset link.";
                break;
            default:
                path = "/Account/Manage/Email";
                form = new() { ["_handler"] = flow == "replacement" ? "change-email" : "send-verification",
                    ["Input.NewEmail"] = Replacement };
                feedback = flow == "replacement" ? "Could not send the email change link." : "Could not send the verification email.";
                break;
        }

        using var response = await Post(client, path, form);
        string body;
        if (flow == "recovery")
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/Account/ForgotPasswordConfirmation", new Uri(client.BaseAddress!, response.Headers.Location!).PathAndQuery);
            body = WebUtility.HtmlDecode(await client.GetStringAsync("/Account/ForgotPasswordConfirmation"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }
        Assert.Contains(feedback, body);
        Assert.Equal(1, provider.Refreshes);
        Assert.Equal(1, provider.Sends);
        var link = Assert.IsType<Uri>(provider.Link);
        Assert.Equal(flow == "register" ? NewAddress : flow == "replacement" ? Replacement : email, provider.Recipient);
        Assert.Equal(flow == "register" ? 1 : 0, fixture.Creates);
        Assert.Equal(0, fixture.Updates);
        var code = QueryHelpers.ParseQuery(link.Query)["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(code), "Expected real synthetic Identity code in the fake provider request.");
        Assert.Contains(logs.Lines, line => line.Contains("GmailEmailSender", StringComparison.Ordinal));
        var captured = string.Join('\n', logs.Lines);
        foreach (var marker in new[] { Diagnostic, "synthetic-secret", "synthetic-refresh", "synthetic-client", "synthetic-access", link.AbsoluteUri, code })
        {
            Assert.False(captured.Contains(marker, StringComparison.Ordinal), "Sensitive marker appeared in captured application logs.");
            Assert.False(body.Contains(marker, StringComparison.Ordinal), "Sensitive marker appeared in public feedback.");
            Assert.False((response.Headers.Location?.OriginalString ?? "").Contains(marker, StringComparison.Ordinal), "Sensitive marker appeared in redirect.");
        }
        // Public account forms legitimately render addresses, but logs must not contain the recipient.
        Assert.False(captured.Contains(provider.Recipient!, StringComparison.OrdinalIgnoreCase), "Recipient appeared in logs.");
    }

    private const string InboundProbeCategory = "BitSprint.IntegrationTests.InboundAccountRequest";
    private const string NewPassword = "Review.Reset+Password2";
    private const string ReplayPassword = "Review.Replay+Password3";
    private const string InvalidCode = "review+malformed/code=";
    private const string WrongUserId = "review+other/user=";
    private const string InboundReplacement = "review+replacement@example.invalid";

    [Theory]
    [InlineData("/Account/ConfirmEmail")]
    [InlineData("/Account/ResetPassword")]
    [InlineData("/Account/ConfirmEmailChange")]
    public async Task ReviewF006_InboundIdentityLinksDoNotLeakInApplicationLogs(string path)
    {
        var isReset = path == "/Account/ResetPassword";
        var isChange = path == "/Account/ConfirmEmailChange";
        var fixture = new AccountFixture { EmailChangeOutcome = isChange ? "post" : null };
        fixture.User.EmailConfirmed = isReset || isChange;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var email = fixture.User.Email!;
        var sender = new OfflineEmailSender(sendSucceeds: true);
        using var logs = new AllCategoryLogger();
        await using var app = new OfflineApp(sender: sender, account: fixture, loggerProvider: logs, publicOrigin: PublicOrigin);
        await using var instrumented = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddTransient<IStartupFilter, InboundRequestWitness>()));
        using var client = instrumented.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });

        var candidateProof = OfflineApp.AdmitClient(client, instrumented.Services);
        var secrets = new List<string>
        {
            candidateProof, email, AccountFixture.Password, NewPassword, ReplayPassword, InvalidCode, WrongUserId,
            "synthetic-client", "synthetic-secret", "synthetic-refresh"
        };
        if (isChange)
        {
            using var login = await Post(client, "/Account/Login", new()
            {
                ["_handler"] = "login", ["Input.Email"] = email, ["Input.Password"] = AccountFixture.Password
            });
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var cookies = login.Headers.GetValues("Set-Cookie")
                .Select(value => Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(value)).ToArray();
            var cookieName = instrumented.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
            Assert.Contains(cookies, cookie => cookie.Name.Value == cookieName);
            secrets.AddRange(cookies.Select(cookie => cookie.Value.ToString()));
        }

        using var issued = isReset
            ? await Post(client, "/Account/ForgotPassword", new()
                { ["_handler"] = "forgot-password", ["Input.Email"] = email })
            : isChange
                ? await Post(client, "/Account/Manage/Email", new()
                    { ["_handler"] = "change-email", ["Input.NewEmail"] = InboundReplacement })
                : await Post(client, "/Account/ResendEmailConfirmation", new()
                    { ["_handler"] = "resend-email-confirmation", ["Input.Email"] = email });
        Assert.Equal(isReset ? HttpStatusCode.Redirect : HttpStatusCode.OK, issued.StatusCode);
        Assert.Equal(isReset ? email : isChange ? InboundReplacement : email,
            isReset ? sender.LastResetRecipient : sender.LastConfirmationRecipient);
        Assert.Equal(1, isReset ? sender.ResetAttempts : sender.DeliveredConfirmations);

        var link = new Uri(WebUtility.HtmlDecode(isReset ? sender.LastResetLink! : sender.LastConfirmationLink!));
        Assert.Equal(path, link.AbsolutePath);
        var query = QueryHelpers.ParseQuery(link.Query);
        var code = query["code"].ToString();
        Assert.NotEmpty(code);
        var identityToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
        Assert.NotEmpty(identityToken);
        secrets.AddRange(query.Values.SelectMany(values => values).OfType<string>());
        secrets.AddRange([identityToken, link.AbsoluteUri, link.PathAndQuery]);
        var invalidKey = isChange ? "userId" : "code";
        var invalidValue = isChange ? WrongUserId : isReset ? InvalidCode
            : WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(InvalidCode + identityToken));
        var invalidQuery = query.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        invalidQuery[invalidKey] = invalidValue;
        var invalidLink = QueryHelpers.AddQueryString(path, invalidQuery);
        secrets.AddRange([invalidValue, invalidLink, new Uri(client.BaseAddress!, invalidLink).AbsoluteUri]);
        var loggerFactory = instrumented.Services.GetRequiredService<ILoggerFactory>();
        var filterOptions = instrumented.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value;
        const string hosting = "Microsoft.AspNetCore.Hosting.Diagnostics";
        const string identity = "Microsoft.AspNetCore.Identity.UserManager";
        Assert.Contains(filterOptions.Rules, rule =>
            rule is { ProviderName: null, CategoryName: null, LogLevel: LogLevel.Information, Filter: null });
        Assert.Contains(filterOptions.Rules, rule =>
            rule is { ProviderName: null, CategoryName: "Microsoft.AspNetCore", LogLevel: LogLevel.Warning, Filter: null });
        foreach (var category in new[] { hosting, identity })
        {
            var logger = loggerFactory.CreateLogger(category);
            Assert.False(logger.IsEnabled(LogLevel.Information));
            Assert.True(logger.IsEnabled(LogLevel.Warning));
            logger.LogInformation("Offline information filter check.");
            logger.LogWarning("Offline warning capture check.");
            Assert.DoesNotContain(logs.Lines, line => line.StartsWith(category + " Information ", StringComparison.Ordinal));
            Assert.Single(logs.Lines, line => line.StartsWith(category + " Warning Offline warning capture check.", StringComparison.Ordinal));
        }
        Assert.True(loggerFactory.CreateLogger(InboundProbeCategory).IsEnabled(LogLevel.Information));
        output.WriteLine("Resolved application levels: default Information, hosting Warning, Identity Warning. Capture provider received both warning probes and filtered both information probes.");

        // Retain every enabled application event from the inbound requests, including rejected requests.
        logs.Lines.Clear();
        using var invalid = await client.GetAsync(invalidLink);
        if (isReset)
        {
            Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
            Assert.Equal(new Uri(client.BaseAddress!, "/Account/InvalidPasswordReset"),
                new Uri(client.BaseAddress!, invalid.Headers.Location!));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
            Assert.Contains(isChange ? "This email change link is invalid or expired." : "Error confirming your email.",
                await invalid.Content.ReadAsStringAsync());
        }
        Assert.Equal(0, fixture.Updates);

        using var preview = await client.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewBody = await preview.Content.ReadAsStringAsync();
        if (!isReset && !isChange)
        {
            Assert.Contains("Account confirmed", previewBody);
            Assert.True(fixture.User.EmailConfirmed);
            Assert.Equal(1, fixture.Updates);
        }
        else
        {
            Assert.Contains(isReset ? "Reset your password." : "Confirm email change", previewBody);
            Assert.Equal(0, fixture.Updates);
            var form = isReset
                ? new Dictionary<string, string>
                {
                    ["_handler"] = "reset-password", ["Input.Email"] = email, ["Input.Code"] = identityToken,
                    ["Input.Password"] = NewPassword, ["Input.ConfirmPassword"] = NewPassword
                }
                : new Dictionary<string, string> { ["_handler"] = "confirm-email-change" };

            using var accepted = await Post(client, link.PathAndQuery, form);
            if (isReset)
            {
                Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
                Assert.Equal(new Uri(client.BaseAddress!, "/Account/ResetPasswordConfirmation"),
                    new Uri(client.BaseAddress!, accepted.Headers.Location!));
                Assert.Equal(PasswordVerificationResult.Success, new PasswordHasher<ApplicationUser>()
                    .VerifyHashedPassword(fixture.User, fixture.User.PasswordHash!, NewPassword));
                form["Input.Password"] = ReplayPassword;
                form["Input.ConfirmPassword"] = ReplayPassword;
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                Assert.Contains("Your email has been changed.", await accepted.Content.ReadAsStringAsync());
                Assert.Equal(InboundReplacement, fixture.User.Email);
            }
            Assert.Equal(1, fixture.Updates);

            using var rejected = await Post(client, link.PathAndQuery, form);
            if (isReset)
            {
                Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
                Assert.Equal(new Uri(client.BaseAddress!, "/Account/InvalidPasswordReset"),
                    new Uri(client.BaseAddress!, rejected.Headers.Location!));
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
                Assert.Contains("This email change link is invalid or expired.", await rejected.Content.ReadAsStringAsync());
            }
            Assert.Equal(1, fixture.Updates);
        }

        var entries = logs.Lines.ToArray();
        var witnesses = entries.Where(line => line.StartsWith(InboundProbeCategory + " Information ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, witnesses.Count(line => line.Contains("GET completed", StringComparison.Ordinal)));
        Assert.Equal(isReset || isChange ? 2 : 0,
            witnesses.Count(line => line.Contains("POST completed", StringComparison.Ordinal)));
        output.WriteLine($"Captured {entries.Length} events for {path}, including {witnesses.Length} request-completion witnesses.");
        var captured = string.Join('\n', entries);
        foreach (var secret in secrets.Where(secret => secret.Length > 0).Distinct())
        {
            foreach (var representation in new[] { secret, Uri.EscapeDataString(secret), WebUtility.UrlEncode(secret),
                WebUtility.HtmlEncode(secret), Uri.UnescapeDataString(secret) }.Distinct())
            {
                Assert.False(captured.Contains(representation, StringComparison.OrdinalIgnoreCase),
                    "A sensitive request value appeared in captured application logs.");
            }
        }
    }

    // Confirms the real request pipeline ran under the effective filters, even when
    // framework request diagnostics are below the logging threshold.
    private sealed class InboundRequestWitness(ILoggerFactory loggerFactory) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var logger = loggerFactory.CreateLogger(InboundProbeCategory);
            app.Use(async (context, proceed) =>
            {
                await proceed(context);
                logger.LogInformation("{Method} completed with HTTP {StatusCode}.",
                    context.Request.Method, context.Response.StatusCode);
            });
            next(app);
        };
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", PublicOrigin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class PrivacyProvider(bool throwTransport) : HttpMessageHandler
    {
        public int Refreshes { get; private set; }
        public int Sends { get; private set; }
        public Uri? Link { get; private set; }
        public string? Recipient { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri == new Uri("https://oauth2.googleapis.com/token"))
            {
                Refreshes++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"access_token":"synthetic-access","expires_in":3600}""") };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new Uri("https://gmail.googleapis.com/gmail/v1/users/me/messages/send"), request.RequestUri);
            Sends++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            using var stream = new MemoryStream(WebEncoders.Base64UrlDecode(json.RootElement.GetProperty("raw").GetString()!));
            var message = MimeMessage.Load(stream);
            Recipient = Assert.Single(message.To.Mailboxes).Address;
            var anchor = Assert.Single(Regex.Matches(message.HtmlBody ?? "", "href=\"([^\"]+)\"").Cast<Match>());
            Link = new Uri(WebUtility.HtmlDecode(anchor.Groups[1].Value));
            var leak = $"{Diagnostic} synthetic-secret synthetic-refresh synthetic-client synthetic-access {Recipient} {Link.AbsoluteUri}";
            if (throwTransport) throw new HttpRequestException(leak);
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            { Content = new StringContent(JsonSerializer.Serialize(new { error = new { message = leak } })) };
        }
    }

    private sealed class AllCategoryLogger : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, this);
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;
        public void Dispose() { }

        private sealed class Capture(string category, AllCategoryLogger provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider.scopes.Push(state);
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{category} {level} {formatter(state, exception)} {exception}");
                AppendValues(state, line);
                provider.scopes.ForEachScope(AppendValues, line);
                provider.Lines.Enqueue(line.ToString());
            }

            private static void AppendValues(object? state, StringBuilder line)
            {
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    foreach (var value in values)
                    {
                        line.Append(' ').Append(value.Key).Append('=').Append(value.Value);
                    }
                }
                else
                {
                    line.Append(' ').Append(state);
                }
            }
        }
    }
}
