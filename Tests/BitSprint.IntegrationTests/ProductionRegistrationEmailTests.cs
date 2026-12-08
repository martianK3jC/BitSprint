using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Xunit;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;

namespace BitSprint.IntegrationTests;

public sealed class ProductionRegistrationEmailTests
{
    private const string PublicOrigin = "https://bitsprint.example.invalid";
    private const string InternalOrigin = "http://bitsprint.example.invalid";
    private const string Address = "new-student@example.invalid";

    [Theory]
    [InlineData(InternalOrigin)]
    [InlineData(PublicOrigin)]
    public async Task RegistrationSavesOnceAndSendsOnlyCanonicalConfirmation(string requestOrigin)
    {
        var fixture = new AccountFixture();
        var provider = new RegistrationProvider(fixture);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateAccountClient(requestOrigin);
        using var registration = await RegisterAsync(client, PublicOrigin, hostileReturn: true);

        var saved = Assert.IsType<ApplicationUser>(fixture.CreatedUser);
        Assert.Equal(1, fixture.Creates);
        Assert.False(saved.EmailConfirmed);
        Assert.False(HasApplicationCookie(app, registration));
        // On the internal HTTP baseline, Gmail rejects the request-derived HTTP URL before dispatch.
        Assert.Equal(1, provider.Sends);
        Assert.Equal(1, provider.Refreshes);
        Assert.True(provider.SavedBeforeProvider);
        Assert.Equal(HttpStatusCode.Redirect, registration.StatusCode);
        Assert.Equal("/Account/RegisterConfirmation", new Uri(client.BaseAddress!, registration.Headers.Location!).AbsolutePath);

        var link = provider.ReadConfirmationLink();
        Assert.True(link.GetLeftPart(UriPartial.Authority) == PublicOrigin, "Confirmation origin was not canonical HTTPS.");
        Assert.Equal("/Account/ConfirmEmail", link.AbsolutePath);
        Assert.True(link.Fragment.Length == 0 && link.UserInfo.Length == 0, "Unexpected URL fragment or credentials.");
        var query = QueryHelpers.ParseQuery(link.Query);
        Assert.True(query.Count == 2 && query.ContainsKey("userId") && query.ContainsKey("code"), "Expected only userId and code in email URL.");
        Assert.True(query["userId"].Count == 1 && query["userId"].ToString() == saved.Id, "Confirmation targets the wrong account.");
        Assert.True(query["code"].Count == 1 && !string.IsNullOrWhiteSpace(query["code"].ToString()), "Missing confirmation code.");

        using var browser = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        using var before = await LoginAsync(browser);
        Assert.False(HasApplicationCookie(app, before));
        using var confirmation = await browser.GetAsync(link.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.Contains("Account confirmed", await confirmation.Content.ReadAsStringAsync());
        Assert.True(fixture.CreatedUser!.EmailConfirmed);
        Assert.False(HasApplicationCookie(app, confirmation));
        using var after = await LoginAsync(browser);
        Assert.True(HasApplicationCookie(app, after));
        Assert.Equal(1, fixture.Creates);
        Assert.Equal(1, provider.Sends);
    }

    [Theory]
    [InlineData("https://evil.example.invalid")]
    [InlineData("https://sub.bitsprint.example.invalid")]
    [InlineData("https://bitsprint.example.invalid.evil.example")]
    public async Task RegistrationRejectsHostOutsideApprovedHostname(string hostileOrigin)
    {
        var fixture = new AccountFixture();
        var provider = new RegistrationProvider(fixture);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(hostileOrigin), AllowAutoRedirect = false });
        using var response = await RegisterAsync(client, hostileOrigin, hostileReturn: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, fixture.Creates);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
    }

    [Theory]
    [InlineData("https://bitsprint.example.invalid:8443")]
    [InlineData("https://bitsprint.example.invalid:80")]
    [InlineData("http://bitsprint.example.invalid:8080")]
    public async Task ReviewBatch2_RegistrationRejectsUnapprovedHostPortsBeforeMutation(string requestOrigin)
    {
        var fixture = new AccountFixture();
        var provider = new RegistrationProvider(fixture);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(requestOrigin), AllowAutoRedirect = false });
        // Supply the actual Host explicitly, so this exercises the port rather than forwarded metadata.
        client.DefaultRequestHeaders.Host = new Uri(requestOrigin).Authority;
        using var response = await RegisterAsync(client, requestOrigin, hostileReturn: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, fixture.Creates);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
    }

    [Theory]
    [InlineData("bitsprint.example.invalid")]
    [InlineData("bitsprint.example.invalid:443")]
    public async Task ReviewBatch2_ApprovedHostAndHttpsPortRemainAccepted(string host)
    {
        var fixture = new AccountFixture();
        var provider = new RegistrationProvider(fixture);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Host = host;
        using var response = await client.GetAsync("/Account/Register");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, fixture.Creates);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
    }

    [Fact]
    public async Task ProviderFailureKeepsSavedAccountEligibleForResendAndShowsSafeFeedback()
    {
        var fixture = new AccountFixture();
        var provider = new RegistrationProvider(fixture, failSend: true);
        var clock = new TestClock();
        await using var app = new OfflineApp(account: fixture, clock: clock, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        using var response = await RegisterAsync(client, PublicOrigin, hostileReturn: false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, provider.Refreshes);
        Assert.Equal(1, provider.Sends);
        Assert.True(provider.SavedBeforeProvider);
        Assert.Equal(1, fixture.Creates);
        Assert.False(HasApplicationCookie(app, response));
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("We couldn't send a confirmation link. Use Resend email confirmation to try again.", body);
        Assert.DoesNotContain("Confirmation link sent.", body);
        Assert.DoesNotContain("synthetic-provider-diagnostic", body);
        Assert.DoesNotContain("synthetic-access", body);
        Assert.False(body.Contains("/Account/ConfirmEmail?", StringComparison.Ordinal), "Confirmation link exposed in public response.");
        var saved = Assert.IsType<ApplicationUser>(fixture.CreatedUser);
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var recovered = await users.FindByEmailAsync(Address);
        Assert.NotNull(recovered);
        Assert.Equal(saved.Id, recovered.Id);
        Assert.False(await users.IsEmailConfirmedAsync(recovered));
        var cooldown = app.Services.GetRequiredService<BitSprint.Components.Account.ConfirmationSendCooldown>();
        clock.Advance(TimeSpan.FromSeconds(60) - TimeSpan.FromTicks(1));
        Assert.False(cooldown.TryBeginAttempt(recovered));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(cooldown.TryBeginAttempt(recovered));
        Assert.Equal(1, provider.Sends);
    }

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string origin, bool hostileReturn) =>
        PostAsync(client, origin, hostileReturn
            ? "/Account/Register?returnUrl=https%3A%2F%2Fevil.example.invalid%2Fcollect%3Fx%3D1"
            : "/Account/Register", new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = Address,
            ["Input.UserName"] = "New_Student",
            ["Input.Password"] = AccountFixture.Password,
            ["Input.ConfirmPassword"] = AccountFixture.Password,
        }, forwarded: true);

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client) =>
        PostAsync(client, PublicOrigin, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = Address, ["Input.Password"] = AccountFixture.Password,
        });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string origin, string path,
        Dictionary<string, string> form, bool forwarded = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (forwarded)
        {
            request.Headers.Add("X-Forwarded-Host", "evil.example.invalid");
            request.Headers.Add("X-Forwarded-Proto", "http");
            request.Headers.Add("Forwarded", "host=evil.example.invalid;proto=http");
        }
        return await client.SendAsync(request);
    }

    private sealed class RegistrationProvider(AccountFixture fixture, bool failSend = false) : HttpMessageHandler
    {
        public int Refreshes { get; private set; }
        public int Sends { get; private set; }
        public bool SavedBeforeProvider { get; private set; } = true;
        private string? raw;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SavedBeforeProvider &= fixture.Creates == 1 && fixture.CreatedUser is { EmailConfirmed: false } user && user.Email == Address;
            if (request.Method == HttpMethod.Post && request.RequestUri == new Uri("https://oauth2.googleapis.com/token"))
            {
                Refreshes++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"synthetic-access","expires_in":3600}""")
                };
            }
            if (request.Method != HttpMethod.Post || request.RequestUri != new Uri("https://gmail.googleapis.com/gmail/v1/users/me/messages/send"))
                throw new InvalidOperationException("Unexpected outbound request in offline registration fixture.");
            Sends++;
            Assert.True(request.Headers.Authorization is { Scheme: "Bearer", Parameter: "synthetic-access" }, "Unexpected authorization header.");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            raw = json.RootElement.GetProperty("raw").GetString();
            return new HttpResponseMessage(failSend ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent(failSend ? """{"error":"synthetic-provider-diagnostic"}""" : """{"id":"synthetic-message"}""")
            };
        }

        public Uri ReadConfirmationLink()
        {
            Assert.True(!string.IsNullOrEmpty(raw), "Expected synthetic MIME request.");
            using var stream = new MemoryStream(WebEncoders.Base64UrlDecode(raw!));
            var message = MimeMessage.Load(stream);
            Assert.Equal("Confirm your BitSprint account", message.Subject);
            Assert.Equal("sender@example.invalid", Assert.Single(message.From.Mailboxes).Address);
            Assert.Equal(Address, Assert.Single(message.To.Mailboxes).Address);
            var anchor = Assert.Single(Regex.Matches(message.HtmlBody ?? "", "href=\"([^\"]+)\"").Cast<Match>());
            return new Uri(WebUtility.HtmlDecode(anchor.Groups[1].Value));
        }
    }
}
