using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using BitSprint.Components.Account;
using BitSprint.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class ProductionEmailOfflineTests
{
    // Reflection keeps the RED baseline compilable before the transport policy exists.
    private static Type GmailTransportPolicy() => Assert.IsAssignableFrom<Type>(
        typeof(Program).Assembly.GetType("BitSprint.Components.Account.GmailTransportPolicy"));

    [Fact]
    public void TransportPolicyDisablesRedirectsAndKeepsDefaultCertificateValidation()
    {
        var factory = GmailTransportPolicy().GetMethod("CreatePrimaryHandler",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(factory);
        using var handler = Assert.IsType<HttpClientHandler>(factory.Invoke(null, null));
        Assert.False(handler.AllowAutoRedirect);
        Assert.Null(handler.ServerCertificateCustomValidationCallback);
    }

    [Theory]
    [InlineData("http://oauth2.googleapis.com/token", false)]
    [InlineData("http://gmail.googleapis.com/gmail/v1/users/me/messages/send", false)]
    [InlineData("https://evil.example.invalid/token", false)]
    [InlineData("https://oauth2.googleapis.com.evil.example/token", false)]
    [InlineData("https://sub.gmail.googleapis.com/token", false)]
    [InlineData("https://gmail.googleapis.com:8443/token", false)]
    [InlineData("https://oauth2.googleapis.com/token", true)]
    [InlineData("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", true)]
    [InlineData("https://synthetic:credential@oauth2.googleapis.com/token", false)]
    [InlineData("https://gmail.googleapis.com/gmail/v1/users/me/messages/send#synthetic", false)]
    [InlineData("https://oauth2.googleapis.com/token", false, "gmail.googleapis.com")]
    [InlineData("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", false, "gmail.googleapis.com:8443")]
    [InlineData("https://oauth2.googleapis.com/token", true, "oauth2.googleapis.com")]
    [InlineData("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", true, "gmail.googleapis.com:443")]
    public async Task TransportPolicyAllowsOnlyApprovedHttpsDestinations(string url, bool allowed, string? host = null)
    {
        var factory = GmailTransportPolicy().GetMethod("CreateRestrictedHandler",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(factory);
        using var provider = new FakeProvider();
        using var handler = Assert.IsAssignableFrom<HttpMessageHandler>(
            factory.Invoke(null, new object[] { provider }));
        using var client = new HttpClient(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent("synthetic")
        };
        request.Headers.Host = host;
        if (allowed)
        {
            using var response = await client.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode);
            Assert.Single(provider.Requests);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(request));
            Assert.Equal("Gmail transport destination is not approved.", error.Message);
            Assert.Empty(provider.Requests);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransportPolicyRedirectResponseDoesNotCauseAnotherProviderRequest(bool redirectToken)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        static Task<HttpResponseMessage> Redirect(HttpRequestMessage request, CancellationToken cancellation)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Content = new StringContent("{}")
            };
            response.Headers.Location = new Uri("https://evil.example.invalid/redirect");
            return Task.FromResult(response);
        }
        if (redirectToken) app.Provider.OnToken = Redirect;
        else app.Provider.OnSend = Redirect;
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendConfirmationLinkAsync(
            new ApplicationUser(), "recipient@example.invalid",
            "https://bitsprint.example.invalid/Account/ConfirmEmail?userId=synthetic&code=synthetic"));
        Assert.Equal(redirectToken ? 1 : 2, app.Provider.Requests.Count);
    }

    // F-005: inspect the actual factory pipeline, not just independent handler settings.
    private static DelegatingHandler FindDestinationGuard(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler outer)
        {
            if (outer.GetType().Name == "DestinationGuard") return outer;
            handler = outer.InnerHandler ?? throw new InvalidOperationException("Incomplete handler chain.");
        }
        throw new InvalidOperationException("Destination guard missing from named Gmail client.");
    }

    [Fact]
    public void ReviewBatch3_CurrentProductionPipelineGuardsDisabledPrimary()
    {
        using var app = new EmailHost(Environments.Production);
        var factory = app.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        using var chain = factory.CreateHandler("Gmail");
        var guard = FindDestinationGuard(chain);
        Assert.NotNull(guard.InnerHandler);
        Assert.Equal("DisabledGmailTransportHandler", guard.InnerHandler.GetType().Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CandidateTransportRequiresBothSettings(bool candidate, bool enabled)
    {
        using var app = new EmailHost(Environments.Production, candidate: candidate,
            overrideValue: ("Gmail:CandidateTransportEnabled", enabled.ToString()));
        using var chain = app.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("Gmail");
        var primary = FindDestinationGuard(chain).InnerHandler;
        if (candidate && enabled)
        {
            var handler = Assert.IsType<HttpClientHandler>(primary);
            Assert.False(handler.AllowAutoRedirect);
            Assert.False(handler.UseProxy);
            Assert.Null(handler.ServerCertificateCustomValidationCallback);
        }
        else
        {
            Assert.IsType<DisabledGmailTransportHandler>(primary);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateTransportLogsOnlyTheSuccessfulRefreshLifetime(bool enabled)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true, candidate: true,
            overrideValue: ("Gmail:CandidateTransportEnabled", enabled.ToString()));
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await SendAsync(sender);
        await SendAsync(sender);
        var events = app.Logs.Lines.Where(line => line.Contains("Gmail OAuth token refreshed", StringComparison.Ordinal)).ToArray();
        if (enabled)
        {
            Assert.Equal("BitSprint.Components.Account.GmailEmailSender Information Gmail OAuth token refreshed. Provider lifetime: 3600 seconds. ",
                Assert.Single(events));
        }
        else
        {
            Assert.Empty(events);
        }
    }

    [Fact]
    public void ReviewBatch3_RealPrimaryUsesSharedClientCompositionWithoutNetwork()
    {
        var policy = GmailTransportPolicy();
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic;
        var configure = policy.GetMethod("ConfigureClient", flags);
        Assert.NotNull(configure);
        var createPrimary = policy.GetMethod("CreatePrimaryHandler", flags);
        Assert.NotNull(createPrimary);

        // Isolated service collection, never the application's live client. Do not send a request.
        var services = new ServiceCollection();
        services.AddLogging();
        Func<IServiceProvider, HttpMessageHandler> primary = _ => Assert.IsType<HttpClientHandler>(createPrimary.Invoke(null, null));
        configure.Invoke(null, new object[] { services.AddHttpClient("Gmail"), primary });
        using var root = services.BuildServiceProvider();
        using var chain = root.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("Gmail");
        var handler = Assert.IsType<HttpClientHandler>(FindDestinationGuard(chain).InnerHandler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ServerCertificateCustomValidationCallback);
    }

    [Theory]
    [InlineData(true, 307, false)]
    [InlineData(true, 307, true)]
    [InlineData(true, 308, false)]
    [InlineData(true, 308, true)]
    [InlineData(false, 307, false)]
    [InlineData(false, 307, true)]
    [InlineData(false, 308, false)]
    [InlineData(false, 308, true)]
    public async Task ReviewBatch3_RedirectNeverReplaysTokenOrSendPost(bool tokenResponse, int status, bool sameHost)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        Task<HttpResponseMessage> Redirect(HttpRequestMessage request, CancellationToken cancellation)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{}") };
            response.Headers.Location = sameHost
                ? new Uri(request.RequestUri!, "/unexpected-redirect")
                : new Uri("https://evil.example.invalid/redirect");
            return Task.FromResult(response);
        }
        if (tokenResponse) app.Provider.OnToken = Redirect;
        else app.Provider.OnSend = Redirect;
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
        Assert.Equal(tokenResponse ? 0 : 1, app.Provider.Requests.Count(r => r.Uri.Host == "gmail.googleapis.com"));
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.AbsolutePath == "/unexpected-redirect" || r.Uri.Host == "evil.example.invalid");
    }

    [Theory]
    [InlineData("Development", "MailpitEmailSender")]
    [InlineData("Production", "GmailEmailSender")]
    [InlineData("Staging", "DisabledAccountEmailSender")]
    public void SelectsSenderForEnvironment(string environment, string senderType)
    {
        using var app = new EmailHost(environment);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        Assert.Equal(senderType, sender.GetType().Name);
    }

    [Fact]
    public async Task ReviewBatch3_ProductionDeliveryRemainsDisabledPendingApproval()
    {
        // No offline transport: the registered primary handler is the production stub itself.
        using var app = new EmailHost(Environments.Production);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        // The named Gmail client has a primary handler configured, and any request through it throws locally.
        var handlerOptions = app.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("Gmail");
        Assert.NotEmpty(handlerOptions.HttpMessageHandlerBuilderActions);
        var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("Gmail");
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PostAsync("https://oauth2.googleapis.com/token", new StringContent("x")));
        Assert.Contains("disabled", direct.Message);

        // A fully valid send reaches the stub (not a validation failure) and surfaces its disabled message.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendConfirmationLinkAsync(
            new ApplicationUser(), "recipient@example.invalid",
            "https://bitsprint.example.invalid/Account/ConfirmEmail?userId=synthetic&code=synthetic"));
        Assert.Equal("Production email delivery is disabled pending independent review and explicit transport activation approval.", direct.Message);
        Assert.Equal(direct.Message, error.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    public void NonProductionHostsStartWithoutGmailAndNeverRegisterGmailTransport(string environment)
    {
        using var app = new EmailHost(environment, includeGmailConfig: false);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        Assert.NotEqual("GmailEmailSender", sender.GetType().Name);
        Assert.DoesNotContain(app.Descriptors, d => d.ImplementationType?.Name == "GmailEmailSender"
            || d.ServiceType.Name == "GmailEmailSender");
        var options = app.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("Gmail");
        Assert.Empty(options.HttpMessageHandlerBuilderActions);
        Assert.Empty(app.Provider.Requests);
    }

    [Theory]
    [InlineData("http://bitsprint.example.invalid/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://evil.example.invalid/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://bitsprint.example.invalid.evil.example/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://sub.bitsprint.example.invalid/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://bitsprint.example.invalid:8443/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://user:pw@bitsprint.example.invalid/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("https://bitsprint.example.invalid/Account/ConfirmEmail?userId=u&code=c#frag")]
    [InlineData("https://bitsprint.example.invalid/Account/Login?returnUrl=%2F")]
    [InlineData("https://bitsprint.example.invalid/account/confirmemail?userId=u&code=c")]
    [InlineData("https://bitsprint.example.invalid/Account/ConfirmEmail/extra?userId=u&code=c")]
    [InlineData("/Account/ConfirmEmail?userId=u&code=c")]
    [InlineData("")]
    public async Task RejectsUnsafeLinksBeforeAnyProviderRequest(string link)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var confirmation = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendConfirmationLinkAsync(new ApplicationUser(), "recipient@example.invalid", link));
        var reset = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendPasswordResetLinkAsync(new ApplicationUser(), "recipient@example.invalid", link));
        Assert.Equal("Could not send account email.", confirmation.Message);
        Assert.Equal("Could not send account email.", reset.Message);
        Assert.Empty(app.Provider.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-address")]
    [InlineData("Name <recipient@example.invalid>")]
    [InlineData("a@example.invalid,b@example.invalid")]
    [InlineData("recipient@example.invalid\r\nBcc: other@example.invalid")]
    public async Task RejectsInvalidOrInjectedRecipientsBeforeAnyProviderRequest(string recipient)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendConfirmationLinkAsync(
            new ApplicationUser(), recipient, ValidLink));
        Assert.Empty(app.Provider.Requests);
    }

    [Theory]
    [InlineData(true, "/Account/ResetPassword?code=synthetic")]
    [InlineData(false, "/Account/ConfirmEmail?userId=synthetic&code=synthetic")]
    [InlineData(false, "/Account/ConfirmEmailChange?userId=synthetic&email=next%40example.invalid&code=synthetic")]
    public async Task ReviewBatch2_CrossFlowLinksRejectedBeforeProviderRequests(bool confirmation, string path)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var link = "https://bitsprint.example.invalid" + path;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => confirmation
            ? sender.SendConfirmationLinkAsync(new ApplicationUser(), "recipient@example.invalid", link)
            : sender.SendPasswordResetLinkAsync(new ApplicationUser(), "recipient@example.invalid", link));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.Empty(app.Provider.Requests);
    }

    [Fact]
    public async Task BuildsDistinctLabelsAndEncodesLinkAndCodeAsData()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        const string origin = "https://bitsprint.example.invalid";

        await sender.SendConfirmationLinkAsync(new ApplicationUser(), "recipient@example.invalid",
            origin + "/Account/ConfirmEmail?userId=u&amp;code=c%2Bd");
        await sender.SendConfirmationLinkAsync(new ApplicationUser(), "recipient@example.invalid",
            origin + "/Account/ConfirmEmailChange?userId=u&amp;email=e&amp;code=c");
        await sender.SendPasswordResetLinkAsync(new ApplicationUser(), "recipient@example.invalid",
            origin + "/Account/ResetPassword?code=c");
        await sender.SendPasswordResetCodeAsync(new ApplicationUser(), "recipient@example.invalid", "AB&lt;1&gt;\"x");

        var messages = app.Provider.Requests.Where(r => r.Uri.Host == "gmail.googleapis.com")
            .Select(r => ParseMime(r.Body)).ToArray();
        Assert.Equal(4, messages.Length);
        Assert.All(messages, m =>
        {
            Assert.Single(m.To.Mailboxes);
            Assert.Empty(m.Cc);
            Assert.Empty(m.Bcc);
            Assert.Equal("sender@example.invalid", m.From.Mailboxes.Single().Address);
        });
        Assert.Equal("Confirm your BitSprint account", messages[0].Subject);
        Assert.Contains("Confirm your account</a>", messages[0].HtmlBody);
        Assert.Contains("href=\"" + origin + "/Account/ConfirmEmail?userId=u&amp;code=c%2Bd\"", messages[0].HtmlBody);
        Assert.Contains("Confirm your new email address</a>", messages[1].HtmlBody);
        Assert.Equal("Reset your BitSprint password", messages[2].Subject);
        Assert.Contains("Reset your password</a>", messages[2].HtmlBody);
        Assert.Contains("AB&lt;1&gt;&quot;x", messages[3].HtmlBody);
        Assert.DoesNotContain("\"x.", messages[3].HtmlBody);
    }

    [Fact]
    public async Task LogsNeverContainSecretsTokensRecipientsOrLinks()
    {
        const string leak = "{\"error\":\"invalid_grant\",\"error_description\":\"synthetic-secret synthetic-refresh synthetic-client recipient@example.invalid\"}";
        var scenarios = new List<Action<FakeProvider>>
        {
            p => p.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(leak) }),
            p => p.OnToken = (_, _) => throw new HttpRequestException("synthetic-secret recipient@example.invalid"),
            p => p.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(leak) }),
            p => p.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(leak) }),
            p => p.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(leak) }),
            p => p.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent(leak) }),
            p => p.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"note\":\"synthetic-secret synthetic-access\"}") }),
            p => p.OnSend = (_, _) => throw new HttpRequestException("synthetic-access code=synthetic"),
        };

        var logLines = new List<string>();
        foreach (var configure in scenarios)
        {
            using var app = new EmailHost(Environments.Production, offlineTransport: true);
            configure(app.Provider);
            var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
            Assert.Equal("Could not send account email.", error.Message);
            logLines.AddRange(app.Logs.Lines);
        }

        Assert.Contains(logLines, line => line.Contains("Gmail", StringComparison.Ordinal));
        var all = string.Join('\n', logLines);
        foreach (var forbidden in new[]
                 {
                     "synthetic-secret", "synthetic-refresh", "synthetic-access", "synthetic-client",
                     "recipient@example.invalid", "code=synthetic", "userId=synthetic"
                 })
        {
            Assert.DoesNotContain(forbidden, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BoundsEndlessSuccessAcknowledgementAndFailsSafely()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var body = new EndlessStream();
        app.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(body.Served, 1, 16 * 1024);
    }

    [Fact]
    public async Task BoundsEndlessTokenResponsesAndBacksOffAfterEndlessErrorBody()
    {
        using var okApp = new EmailHost(Environments.Production, offlineTransport: true);
        var okBody = new EndlessStream();
        okApp.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(okBody) });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SendAsync(okApp.Services.GetRequiredService<IEmailSender<ApplicationUser>>())).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(okBody.Served, 1, 16 * 1024);
        Assert.DoesNotContain(okApp.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");

        using var errApp = new EmailHost(Environments.Production, offlineTransport: true);
        var errBody = new EndlessStream();
        errApp.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(errBody) });
        var errSender = errApp.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(errSender)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(errBody.Served, 1, 16 * 1024);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(errSender));
        Assert.Single(errApp.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task TreatsOtherClientErrorsAsRejectionWithoutPauseReplayOrTokenInvalidation(HttpStatusCode status)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var attempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(status));
        };
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, attempts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, attempts);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
    }

    [Fact]
    public async Task BacksOffRefreshWithGrowingIntervalAfterServerErrors()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        int Tokens() => app.Provider.Requests.Count(r => r.Uri.Host == "oauth2.googleapis.com");

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(59));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(119));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(3, Tokens());
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public async Task NonObjectJsonTokenSuccessBodyFailsSanitizedWithoutSending(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public async Task NonObjectJsonSendAcknowledgementFailsSanitized(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public async Task NonObject403BodyFailsSanitizedAsPermissionErrorWithoutPause(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var attempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(payload) });
        };
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public async Task NonObjectInvalidGrantBodyFailsSanitizedAndStillBacksOffRefresh(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
    }

    [Theory]
    [InlineData("{\"error\":[]}")]
    [InlineData("{\"error\":\"x\"}")]
    [InlineData("{\"error\":{\"errors\":{}}}")]
    [InlineData("{\"error\":{\"errors\":[1,\"x\",null,[],{\"reason\":5}]}}")]
    public async Task WrongTypedNestedFieldsIn403FailSanitizedWithoutPause(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var attempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(payload) });
        };
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("{\"id\":123}")]
    [InlineData("{\"id\":null}")]
    [InlineData("{\"id\":[]}")]
    public async Task WrongTypedAcknowledgementIdFailsSanitized(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
    }

    [Theory]
    [InlineData("{\"access_token\":123,\"expires_in\":3600}")]
    [InlineData("{\"access_token\":[],\"expires_in\":3600}")]
    [InlineData("{\"access_token\":\"x\",\"expires_in\":3600.5}")]
    [InlineData("{\"access_token\":\"x\",\"expires_in\":1e10}")]
    public async Task WrongTypedTokenFieldsFailSanitizedWithoutSending(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    [Theory]
    [InlineData("{\"error\":123}")]
    [InlineData("{\"error\":{}}")]
    public async Task WrongTypedInvalidGrantBodyFailsSanitizedAndBacksOff(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"access_token\":\"x\"}")]
    [InlineData("{\"access_token\":\"x\",\"expires_in\":0}")]
    [InlineData("{\"access_token\":\"x\",\"expires_in\":\"3600\"}")]
    [InlineData("{\"access_token\":\"\",\"expires_in\":3600}")]
    public async Task RejectsMalformedTokenPayloadWithoutSending(string payload)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    [Theory]
    [InlineData("Gmail:ClientSecret", "")]
    [InlineData("AccountEmail:PublicOrigin", "http://bitsprint.example.invalid")]
    [InlineData("Gmail:SenderAddress", "BitSprint <sender@example.invalid>")]
    public void RejectsInvalidProductionConfigurationBeforeAnyProviderRequest(string key, string value)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true, overrideValue: (key, value));
        var error = Assert.ThrowsAny<Exception>(() => app.Services);
        Assert.Contains(key, error.ToString());
        Assert.DoesNotContain("synthetic-secret", error.ToString());
        Assert.Empty(app.Provider.Requests);
    }

    [Fact]
    public async Task SendsOneRecipientMimeToFixedHttpsEndpoints()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        Assert.Empty(app.Provider.Requests);

        await SendAsync(sender);

        var requests = app.Provider.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal("https://oauth2.googleapis.com/token", requests[0].Uri.AbsoluteUri);
        Assert.Contains("grant_type=refresh_token", requests[0].Body);
        Assert.Equal("https://gmail.googleapis.com/gmail/v1/users/me/messages/send", requests[1].Uri.AbsoluteUri);
        Assert.Equal("Bearer synthetic-access", requests[1].Authorization);
        Assert.All(requests, request => Assert.Equal(HttpMethod.Post, request.Method));
        using var json = JsonDocument.Parse(requests[1].Body);
        var mime = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(json.RootElement.GetProperty("raw").GetString()!));
        Assert.Contains("From: sender@example.invalid", mime);
        Assert.Contains("To: recipient@example.invalid", mime);
        Assert.Contains("Subject: Confirm your BitSprint account", mime);
        Assert.Contains("text/html", mime);
    }

    [Fact]
    public async Task RefreshesOnceAcrossConcurrentSendsThenRenewsOnExpiryAndRestart()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendAsync(sender)));
        Assert.Single(app.Provider.Requests, request => request.Uri.Host == "oauth2.googleapis.com");
        app.Clock.Advance(TimeSpan.FromHours(1));
        await SendAsync(sender);
        Assert.Equal(2, app.Provider.Requests.Count(request => request.Uri.Host == "oauth2.googleapis.com"));

        using var restarted = new EmailHost(Environments.Production, offlineTransport: true);
        await SendAsync(restarted.Services.GetRequiredService<IEmailSender<ApplicationUser>>());
        Assert.Single(restarted.Provider.Requests, request => request.Uri.Host == "oauth2.googleapis.com");
    }

    [Fact]
    public async Task InvalidatesCachedTokenOn401WithoutBlindReplayThenRefreshesNextSend()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sendAttempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            sendAttempts++;
            return sendAttempts == 1
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"synthetic-message"}""")
                });
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, sendAttempts);
        Assert.Single(app.Provider.Requests, request => request.Uri.Host == "oauth2.googleapis.com");

        await SendAsync(sender);
        Assert.Equal(2, sendAttempts);
        Assert.Equal(2, app.Provider.Requests.Count(request => request.Uri.Host == "oauth2.googleapis.com"));
    }

    [Fact]
    public async Task BacksOffSubsequentRefreshesAfterInvalidGrant()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_grant"}""")
        });

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Single(app.Provider.Requests, request => request.Uri.Host == "oauth2.googleapis.com");

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Single(app.Provider.Requests, request => request.Uri.Host == "oauth2.googleapis.com");
    }

    [Fact]
    public async Task PausesOnQuota403ButNotPermission403()
    {
        using var quotaApp = new EmailHost(Environments.Production, offlineTransport: true);
        quotaApp.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":403,"errors":[{"reason":"rateLimitExceeded"}]}}""")
        });
        var quotaSender = quotaApp.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(quotaSender));
        var requestsAfterFirst = quotaApp.Provider.Requests.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(quotaSender));
        Assert.Equal(requestsAfterFirst, quotaApp.Provider.Requests.Count);

        using var permApp = new EmailHost(Environments.Production, offlineTransport: true);
        permApp.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":403,"errors":[{"reason":"insufficientPermissions"}]}}""")
        });
        var permSender = permApp.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(permSender));
        var permRequestsAfterFirst = permApp.Provider.Requests.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(permSender));
        Assert.Equal(permRequestsAfterFirst + 1, permApp.Provider.Requests.Count);
    }

    [Fact]
    public async Task HonorsRetryAfterOn429ThenResumesAfterWindow()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sendAttempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            sendAttempts++;
            if (sendAttempts == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "120");
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"synthetic-message"}""")
            });
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, sendAttempts);

        app.Clock.Advance(TimeSpan.FromSeconds(119));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, sendAttempts);

        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await SendAsync(sender);
        Assert.Equal(2, sendAttempts);
    }

    [Fact]
    public async Task EnforcesAdmissionBudgetAndReplenishesOverTime()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        for (var i = 0; i < 10; i++)
        {
            await SendAsync(sender);
        }

        var countAtLimit = app.Provider.Requests.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(countAtLimit, app.Provider.Requests.Count);

        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await SendAsync(sender);
        Assert.Equal(countAtLimit + 1, app.Provider.Requests.Count);
    }

    [Fact]
    public async Task FailsSafelyOnUncertain5xxAndMalformedAckWithoutReplay()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sendAttempts = 0;
        app.Provider.OnSend = (_, _) =>
        {
            sendAttempts++;
            return sendAttempts == 1
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"unexpected":true}""")
                });
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(1, sendAttempts);

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal(2, sendAttempts);
    }

    [Fact]
    public async Task EnforcesDeadlineDuringSendWithoutReplay()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var sendAttempts = 0;
        app.Provider.OnSend = async (_, ct) =>
        {
            sendAttempts++;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var sendTask = SendAsync(sender);
        await app.Provider.SendReached.Task.WaitAsync(Wait);

        app.Clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        Assert.False(sendTask.IsCompleted);
        app.Clock.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sendTask).WaitAsync(Wait);
        Assert.Equal(1, sendAttempts);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
    }

    [Fact]
    public async Task EnforcesDeadlineDuringTokenRefreshWithoutSending()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var sendTask = SendAsync(sender);
        await app.Provider.TokenReached.Task.WaitAsync(Wait);

        app.Clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sendTask).WaitAsync(Wait);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    [Fact]
    public async Task EnforcesDeadlineWhileWaitingForRefreshGate()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        var releaseLeader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The leader ignores cancellation so only the waiter's own deadline can end the waiter.
        app.Provider.OnToken = async (_, _) =>
        {
            await releaseLeader.Task;
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var leader = SendAsync(sender);
        await app.Provider.TokenReached.Task.WaitAsync(Wait);
        // The call runs synchronously to the pending refresh-gate wait before returning.
        var waiter = SendAsync(sender);
        Assert.False(waiter.IsCompleted);

        app.Clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiter).WaitAsync(Wait);
        Assert.False(leader.IsCompleted);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");

        releaseLeader.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => leader).WaitAsync(Wait);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
    }

    // T016 corrective batch 1: F-001, F-002, F-004. All provider I/O is fake.
    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.BadRequest)]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    public async Task ReviewBatch1_ResponseReadFailureIsSanitizedWithoutReplay(bool tokenResponse, HttpStatusCode status)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        static HttpResponseMessage BrokenResponse(HttpStatusCode statusCode) => new(statusCode)
        {
            Content = new StreamContent(new BrokenResponseStream())
        };
        if (tokenResponse)
            app.Provider.OnToken = (_, _) => Task.FromResult(BrokenResponse(status));
        else
            app.Provider.OnSend = (_, _) => Task.FromResult(BrokenResponse(status));

        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender)).WaitAsync(Wait);
        Assert.Equal("Could not send account email.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
        Assert.Equal(tokenResponse ? 0 : 1, app.Provider.Requests.Count(r => r.Uri.Host == "gmail.googleapis.com"));
        Assert.DoesNotContain("synthetic-stream-secret", string.Join("\n", app.Logs.Lines));

        if (tokenResponse)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
            Assert.Single(app.Provider.Requests);
            app.Clock.Advance(TimeSpan.FromSeconds(60));
            app.Provider.OnToken = null;
            await SendAsync(sender);
            Assert.Equal(2, app.Provider.Requests.Count(r => r.Uri.Host == "oauth2.googleapis.com"));
            Assert.Single(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
        }
    }

    [Theory]
    [InlineData("abc def")]
    [InlineData("abc\r\ndef")]
    [InlineData("abc\tdef")]
    [InlineData("abc=def")]
    [InlineData("=abc")]
    [InlineData("abc\u00e9")]
    [InlineData("abc,def")]
    public async Task ReviewBatch1_MalformedBearerIsRejectedBeforeSendOrCache(string token)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { access_token = token, expires_in = 3600 }))
        });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Equal("Could not send account email.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Single(app.Provider.Requests);
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");

        app.Provider.OnToken = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender));
        Assert.Single(app.Provider.Requests);
        app.Clock.Advance(TimeSpan.FromSeconds(60));
        await SendAsync(sender);
        Assert.Equal(2, app.Provider.Requests.Count(r => r.Uri.Host == "oauth2.googleapis.com"));
        var send = Assert.Single(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
        Assert.Equal("Bearer synthetic-access", send.Authorization);
    }

    [Fact]
    public async Task ReviewBatch1_ValidBearerAlphabetAndTrailingPaddingAreAccepted()
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        const string token = "Ab09-._~+/==";
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { access_token = token, expires_in = 3600 }))
        });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        await SendAsync(sender);
        await SendAsync(sender);
        Assert.Single(app.Provider.Requests, r => r.Uri.Host == "oauth2.googleapis.com");
        var sends = app.Provider.Requests.Where(r => r.Uri.Host == "gmail.googleapis.com").ToArray();
        Assert.Equal(2, sends.Length);
        Assert.All(sends, r => Assert.Equal("Bearer " + token, r.Authorization));
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("deadline")]
    [InlineData("malformed-json")]
    [InlineData("invalid-payload")]
    public async Task ReviewBatch1_RefreshFailuresBackOffAndRecoverAtExactBoundaries(string failure)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, ct) =>
        {
            if (failure == "transport")
                throw new HttpRequestException("synthetic-refresh-secret");
            if (failure == "deadline")
            {
                app.Clock.Advance(TimeSpan.FromSeconds(10));
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Fixture deadline did not cancel.");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(failure == "malformed-json" ? "not json" : "{}")
            });
        };
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        int Tokens() => app.Provider.Requests.Count(r => r.Uri.Host == "oauth2.googleapis.com");
        async Task Fails()
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender)).WaitAsync(Wait);
            Assert.Equal("Could not send account email.", error.Message);
            Assert.Null(error.InnerException);
        }

        await Fails();
        Assert.Equal(1, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await Fails();
        Assert.Equal(1, Tokens());
        app.Clock.Advance(TimeSpan.FromTicks(1));
        await Fails();
        Assert.Equal(2, Tokens());
        app.Clock.Advance(TimeSpan.FromSeconds(120) - TimeSpan.FromTicks(1));
        await Fails();
        Assert.Equal(2, Tokens());
        Assert.DoesNotContain(app.Provider.Requests, r => r.Uri.Host == "gmail.googleapis.com");
        app.Clock.Advance(TimeSpan.FromTicks(1));
        app.Provider.OnToken = null;
        await SendAsync(sender);
        await SendAsync(sender);
        Assert.Equal(3, Tokens());
        Assert.Equal(2, app.Provider.Requests.Count(r => r.Uri.Host == "gmail.googleapis.com"));
        Assert.DoesNotContain("synthetic-refresh-secret", string.Join("\n", app.Logs.Lines));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"access_token":"synthetic-malformed-credential\uD800","expires_in":3600}""",
        "returned an invalid token payload")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"synthetic-malformed-credential\uD800"}""", "failed with HTTP 400")]
    public async Task ReviewR001_MalformedOAuthUnicodeIsSanitizedAndBacksOffOnce(
        HttpStatusCode status, string payload, string diagnostic)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnToken = (_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(payload)
        });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();
        int CountRefreshes() => app.Provider.Requests.Count(request => request.Uri.Host == "oauth2.googleapis.com");

        await AssertSanitizedDeliveryFailureAsync(sender);
        Assert.Equal(1, CountRefreshes());
        app.Clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await AssertSanitizedDeliveryFailureAsync(sender);
        Assert.Equal(1, CountRefreshes());
        app.Clock.Advance(TimeSpan.FromTicks(1));
        await AssertSanitizedDeliveryFailureAsync(sender);
        Assert.Equal(2, CountRefreshes());
        app.Clock.Advance(TimeSpan.FromSeconds(120) - TimeSpan.FromTicks(1));
        await AssertSanitizedDeliveryFailureAsync(sender);
        Assert.Equal(2, CountRefreshes());
        Assert.All(app.Provider.Requests, request => Assert.Equal("oauth2.googleapis.com", request.Uri.Host));
        Assert.Equal(2, app.Logs.Lines.Count(line => line.Contains(diagnostic, StringComparison.Ordinal)));
        Assert.Equal(2, app.Logs.Lines.Count(line => line.Contains("refresh suppressed during backoff", StringComparison.Ordinal)));

        app.Clock.Advance(TimeSpan.FromTicks(1));
        app.Provider.OnToken = null;
        await SendAsync(sender).WaitAsync(Wait);
        await SendAsync(sender).WaitAsync(Wait);
        Assert.Equal(3, CountRefreshes());
        var sends = app.Provider.Requests.Where(request => request.Uri.Host == "gmail.googleapis.com").ToArray();
        Assert.Equal(2, sends.Length);
        Assert.All(sends, request => Assert.Equal("Bearer synthetic-access", request.Authorization));
        AssertMalformedProviderDataIsAbsent(app);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"id":"synthetic-malformed-credential\uD800"}""", "malformed acknowledgement")]
    [InlineData(HttpStatusCode.Forbidden,
        """{"error":{"errors":[{"reason":"synthetic-malformed-credential\uD800"}]}}""", "HTTP 403 permission or configuration error")]
    public async Task ReviewR001_MalformedGmailUnicodeIsSanitizedWithoutReplay(
        HttpStatusCode status, string payload, string diagnostic)
    {
        using var app = new EmailHost(Environments.Production, offlineTransport: true);
        app.Provider.OnSend = (_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(payload)
        });
        var sender = app.Services.GetRequiredService<IEmailSender<ApplicationUser>>();

        await AssertSanitizedDeliveryFailureAsync(sender);
        Assert.Collection(app.Provider.Requests,
            request => Assert.Equal("oauth2.googleapis.com", request.Uri.Host),
            request => Assert.Equal("gmail.googleapis.com", request.Uri.Host));
        Assert.Single(app.Logs.Lines, line => line.Contains(diagnostic, StringComparison.Ordinal));

        app.Provider.OnSend = null;
        await SendAsync(sender).WaitAsync(Wait);
        Assert.Equal(3, app.Provider.Requests.Count);
        Assert.Equal("gmail.googleapis.com", app.Provider.Requests.Last().Uri.Host);
        Assert.Equal("Bearer synthetic-access", app.Provider.Requests.Last().Authorization);
        AssertMalformedProviderDataIsAbsent(app);
    }

    private static async Task AssertSanitizedDeliveryFailureAsync(IEmailSender<ApplicationUser> sender)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(sender)).WaitAsync(Wait);
        Assert.Equal("Could not send account email.", error.Message);
        Assert.Null(error.InnerException);
    }

    private static void AssertMalformedProviderDataIsAbsent(EmailHost app)
    {
        var captured = string.Join('\n', app.Logs.Lines);
        foreach (var marker in new[] { "synthetic-malformed-credential", @"\uD800", "synthetic-secret",
            "synthetic-refresh", "synthetic-client", "synthetic-access" })
        {
            Assert.False(captured.Contains(marker, StringComparison.Ordinal), "Sensitive provider data appeared in logs.");
        }
    }

    private sealed class BrokenResponseStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("synthetic-stream-secret");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("synthetic-stream-secret"));
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string ValidLink = "https://bitsprint.example.invalid/Account/ConfirmEmail?userId=synthetic&amp;code=synthetic";

    private static MimeMessage ParseMime(string requestBody)
    {
        using var json = JsonDocument.Parse(requestBody);
        var bytes = WebEncoders.Base64UrlDecode(json.RootElement.GetProperty("raw").GetString()!);
        return MimeMessage.Load(new MemoryStream(bytes));
    }

    private sealed class EndlessStream : Stream
    {
        public long Served { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'a', offset, count);
            Served += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill((byte)'a');
            Served += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Lines);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category} {logLevel} {formatter(state, exception)} {exception}");
        }
    }

    private static Task SendAsync(IEmailSender<ApplicationUser> sender) =>
        sender.SendConfirmationLinkAsync(new ApplicationUser(), "recipient@example.invalid",
            "https://bitsprint.example.invalid/Account/ConfirmEmail?userId=synthetic&amp;code=synthetic");

    private sealed class EmailHost(string environment, bool offlineTransport = false,
        (string Key, string Value)? overrideValue = null, bool includeGmailConfig = true, bool candidate = false) : WebApplicationFactory<Program>
    {
        public FakeProvider Provider { get; } = new();
        public MutableClock Clock { get; } = new();
        public CapturingLoggerProvider Logs { get; } = new();
        public IReadOnlyList<ServiceDescriptor> Descriptors { get; private set; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:BitSprintPostgres"] =
                        "Host=offline.invalid;Database=offline;Username=offline;Password=offline;SSL Mode=VerifyFull"
                };
                if (includeGmailConfig)
                {
                    settings["AccountEmail:PublicOrigin"] = "https://bitsprint.example.invalid";
                    settings["Gmail:SenderAddress"] = "sender@example.invalid";
                    settings["Gmail:ClientId"] = "synthetic-client";
                    settings["Gmail:ClientSecret"] = "synthetic-secret";
                    settings["Gmail:RefreshToken"] = "synthetic-refresh";
                }
                if (overrideValue is { } value)
                {
                    settings[value.Key] = value.Value;
                }
                if (candidate)
                {
                    settings["CandidateAccess:Enabled"] = "true";
                    settings["CandidateAccess:Secret"] = OfflineCandidateKeys.TesterSecret;
                    settings["CandidateAccess:Recipients:0"] = "recipient@example.invalid";
                }
                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureLogging(logging => logging.AddProvider(Logs));
            builder.ConfigureTestServices(services =>
            {
                Descriptors = services.ToList();
                if (candidate)
                {
                    OfflineCandidateKeys.Configure(services, new OfflineCandidateKeys.MemoryRepository());
                }
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                if (offlineTransport)
                {
                    services.AddHttpClient("Gmail").ConfigurePrimaryHttpMessageHandler(() => Provider);
                }
            });
        }
    }

    private sealed class MutableClock : TimeProvider
    {
        private DateTimeOffset utcNow = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> timers = new();

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan interval)
        {
            utcNow += interval;
            List<ManualTimer> due;
            lock (timers)
            {
                due = timers.Where(t => t.DueAt <= utcNow).ToList();
                foreach (var t in due)
                {
                    timers.Remove(t);
                }
            }

            foreach (var t in due)
            {
                t.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : utcNow + dueTime);
            lock (timers)
            {
                timers.Add(timer);
            }
            return timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
        {
            public DateTimeOffset DueAt { get; private set; } = dueAt;
            private bool disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed) return false;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : DueAt;
                return true;
            }

            public void Fire()
            {
                if (!disposed) callback(state);
            }

            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { disposed = true; return ValueTask.CompletedTask; }
        }
    }

    private sealed record CapturedRequest(Uri Uri, HttpMethod Method, string? Authorization, string Body);

    private sealed class FakeProvider : HttpMessageHandler
    {
        public ConcurrentQueue<CapturedRequest> Requests { get; } = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? OnToken { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? OnSend { get; set; }
        public TaskCompletionSource TokenReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new CapturedRequest(request.RequestUri!, request.Method,
                request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));

            if (request.RequestUri!.Host == "oauth2.googleapis.com")
            {
                TokenReached.TrySetResult();
                if (OnToken is not null)
                {
                    return await OnToken(request, cancellationToken);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"synthetic-access","expires_in":3600}""")
                };
            }

            SendReached.TrySetResult();
            if (OnSend is not null)
            {
                return await OnSend(request, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"synthetic-message"}""")
            };
        }
    }
}
