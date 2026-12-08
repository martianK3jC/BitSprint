using Microsoft.AspNetCore.DataProtection;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitSprint.Components.Account;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Xunit;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;

namespace BitSprint.IntegrationTests;

public sealed class ProductionResendEmailTests
{
    private const string PublicOrigin = "https://bitsprint.example.invalid";
    private const string RequestOrigin = "http://bitsprint.example.invalid";
    private const string Neutral = "If your account needs confirmation, check your email for a confirmation link.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothEntryPointsSendCanonicalLink(bool fromConfirmation)
    {
        var fixture = new AccountFixture();
        var provider = new ResendProvider();
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(RequestOrigin), AllowAutoRedirect = false });
        var token = Protect(app, fixture.User.Id);
        await Resend(client, fromConfirmation, fixture.User.Email!.ToUpperInvariant(), token);
        Assert.Equal(1, provider.Sends);
        Assert.Equal(1, provider.Refreshes);
        provider.AssertLink(fixture.User.Email!, fixture.User.Id);
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(false, "confirmed")]
    [InlineData(true, "missing")]
    [InlineData(true, "confirmed")]
    [InlineData(true, "tampered")]
    public async Task IneligibleRequestsRemainNeutral(bool fromConfirmation, string scenario)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = scenario == "confirmed";
        var provider = new ResendProvider();
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        var token = scenario == "tampered" ? "invalid-token" :
            Protect(app, scenario == "missing" ? "missing-user" : fixture.User.Id);
        await Resend(client, fromConfirmation,
            scenario == "missing" ? "missing@example.invalid" : fixture.User.Email!, token);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSendSharesExactCooldownAcrossEntryPoints(bool firstFromConfirmation)
    {
        var fixture = new AccountFixture();
        var provider = new ResendProvider(failSend: true);
        var clock = new TestClock();
        await using var app = new OfflineApp(account: fixture, clock: clock, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(RequestOrigin), AllowAutoRedirect = false });
        var token = Protect(app, fixture.User.Id);
        await Resend(client, firstFromConfirmation, fixture.User.Email!, token);
        Assert.Equal(1, provider.Sends);
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        await Resend(client, !firstFromConfirmation, fixture.User.Email!.ToUpperInvariant(), token);
        Assert.Equal(1, provider.Sends);
        clock.Advance(TimeSpan.FromTicks(1));
        await Resend(client, !firstFromConfirmation, fixture.User.Email!, token);
        Assert.Equal(2, provider.Sends);
        provider.AssertLink(fixture.User.Email!, fixture.User.Id);
    }

    private static string Protect(OfflineApp app, string id)
    {
        using var scope = app.Services.CreateScope();
        return scope.ServiceProvider
            .GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("BitSprint.RegisterConfirmationResend.v1")
            .ToTimeLimitedDataProtector()
            .Protect(id, TimeSpan.FromMinutes(30));
    }

    private static async Task Resend(HttpClient client, bool fromConfirmation, string email, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            fromConfirmation ? "/Account/RegisterConfirmation" : "/Account/ResendEmailConfirmation")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_handler"] = fromConfirmation ? "resend-from-confirmation" : "resend-email-confirmation",
                [fromConfirmation ? "ResendInput.Token" : "Input.Email"] = fromConfirmation ? token : email
            })
        };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("X-Forwarded-Host", "evil.example.invalid");
        request.Headers.Add("X-Forwarded-Proto", "http");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(Neutral, body);
        Assert.DoesNotContain("synthetic-provider-diagnostic", body);
        Assert.DoesNotContain("/Account/ConfirmEmail?", body);
    }

    private sealed class ResendProvider(bool failSend = false) : HttpMessageHandler
    {
        public int Refreshes { get; private set; }
        public int Sends { get; private set; }
        private string? raw;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri == new Uri("https://oauth2.googleapis.com/token"))
            {
                Refreshes++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"synthetic-access","expires_in":3600}""")
                };
            }
            if (request.Method != HttpMethod.Post || request.RequestUri != new Uri("https://gmail.googleapis.com/gmail/v1/users/me/messages/send"))
                throw new InvalidOperationException("Unexpected offline provider request.");
            Sends++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            raw = json.RootElement.GetProperty("raw").GetString();
            return new HttpResponseMessage(failSend ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent(failSend ? """{"error":"synthetic-provider-diagnostic"}""" : """{"id":"synthetic-message"}""")
            };
        }

        public void AssertLink(string email, string id)
        {
            Assert.True(!string.IsNullOrEmpty(raw), "Expected synthetic MIME request.");
            using var stream = new MemoryStream(WebEncoders.Base64UrlDecode(raw!));
            var message = MimeMessage.Load(stream);
            Assert.Equal(email, Assert.Single(message.To.Mailboxes).Address);
            Assert.Equal("Confirm your BitSprint account", message.Subject);
            var anchor = Assert.Single(Regex.Matches(message.HtmlBody ?? "", "href=\"([^\"]+)\"").Cast<Match>());
            var link = new Uri(WebUtility.HtmlDecode(anchor.Groups[1].Value));
            Assert.True(link.GetLeftPart(UriPartial.Authority) == PublicOrigin, "Expected canonical HTTPS origin.");
            Assert.Equal("/Account/ConfirmEmail", link.AbsolutePath);
            var query = QueryHelpers.ParseQuery(link.Query);
            Assert.Equal(2, query.Count);
            Assert.True(query.TryGetValue("userId", out var userId) && userId == id, "Expected intended account.");
            Assert.True(query.TryGetValue("code", out var code) && !string.IsNullOrWhiteSpace(code), "Expected confirmation code.");
        }
    }
}
