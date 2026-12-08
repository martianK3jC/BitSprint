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

public sealed class ProductionRecoveryEmailTests
{
    private const string PublicOrigin = "https://bitsprint.example.invalid";
    private const string InternalOrigin = "http://bitsprint.example.invalid";
    private const string NeutralPath = "/Account/ForgotPasswordConfirmation";
    private const string NewPassword = "New.Test-Password2";

    [Theory]
    [InlineData(InternalOrigin, true)]
    [InlineData(InternalOrigin, false)]
    [InlineData(PublicOrigin, true)]
    [InlineData(PublicOrigin, false)]
    public async Task ConfirmedAccountUsesCanonicalWireLinkAndNeutralFeedback(string origin, bool deliverySucceeds)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        var provider = new RecoveryProvider(deliverySucceeds);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateAccountClient(origin);
        await RequestRecovery(client, fixture.User.Email!.ToUpperInvariant());
        Assert.Equal(1, provider.Refreshes);
        Assert.Equal(1, provider.Sends);
        provider.ReadResetLink(fixture.User.Email!);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal(0, fixture.Creates);
    }

    [Theory]
    [InlineData("missing@example.invalid", true)]
    [InlineData("student@example.invalid", false)]
    public async Task IneligibleRecoveryIsNeutralWithoutProviderRequests(string email, bool confirmed)
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = confirmed;
        var provider = new RecoveryProvider(true);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        await RequestRecovery(client, email);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
        Assert.Equal(0, fixture.Updates);
    }

    [Fact]
    public async Task DeliveredResetLinkChangesPasswordOnceAndAllowsNewPasswordSignIn()
    {
        var fixture = new AccountFixture();
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        var originalStamp = fixture.User.SecurityStamp;
        var provider = new RecoveryProvider(true);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var requester = app.CreateAccountClient(InternalOrigin);
        await RequestRecovery(requester, fixture.User.Email!);
        Assert.Equal(1, provider.Sends);
        var link = provider.ReadResetLink(fixture.User.Email!);
        using var browser = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        using var preview = await browser.GetAsync(link.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal(0, fixture.Updates);
        Assert.False(HasApplicationCookie(app, preview));

        using var reset = await SubmitReset(browser, link.PathAndQuery, fixture.User.Email!, NewPassword);
        Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        Assert.Equal("/Account/ResetPasswordConfirmation", new Uri(browser.BaseAddress!, reset.Headers.Location!).AbsolutePath);
        Assert.False(HasApplicationCookie(app, reset));
        Assert.Equal(1, fixture.Updates);
        Assert.NotEqual(originalStamp, fixture.User.SecurityStamp);
        using var replay = await SubmitReset(browser, link.PathAndQuery, fixture.User.Email!, "Other.Test-Password3");
        Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal("/Account/InvalidPasswordReset", new Uri(browser.BaseAddress!, replay.Headers.Location!).AbsolutePath);
        Assert.Equal(1, fixture.Updates);
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.False(await users.CheckPasswordAsync(fixture.User, AccountFixture.Password));
            Assert.True(await users.CheckPasswordAsync(fixture.User, NewPassword));
        }
        using var login = await Post(browser, "/Account/Login", new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = NewPassword
        });
        Assert.True(HasApplicationCookie(app, login));
        Assert.Equal(1, provider.Sends);
    }

    private static Task<HttpResponseMessage> SubmitReset(HttpClient client, string path, string email, string password) =>
        Post(client, path, new()
        {
            ["_handler"] = "reset-password", ["Input.Email"] = email,
            ["Input.Password"] = password, ["Input.ConfirmPassword"] = password
        });

    private static async Task RequestRecovery(HttpClient client, string email)
    {
        using var response = await Post(client, "/Account/ForgotPassword", new()
        {
            ["_handler"] = "forgot-password", ["Input.Email"] = email
        }, forwarded: true);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var destination = new Uri(client.BaseAddress!, response.Headers.Location!);
        Assert.Equal(NeutralPath, destination.PathAndQuery);
        Assert.Equal(client.BaseAddress!.GetLeftPart(UriPartial.Authority), destination.GetLeftPart(UriPartial.Authority));
        var body = WebUtility.HtmlDecode(await client.GetStringAsync(NeutralPath));
        Assert.Contains("If your account can be recovered, check your email for a password reset link.", body);
        Assert.DoesNotContain("/Account/ResetPassword?", body);
        Assert.DoesNotContain("synthetic-provider-diagnostic", body);
        Assert.DoesNotContain("synthetic-access", body);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, Dictionary<string, string> form, bool forwarded = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (forwarded)
        {
            request.Headers.Add("X-Forwarded-Host", "evil.example.invalid");
            request.Headers.Add("X-Forwarded-Proto", "http");
            request.Headers.Add("Forwarded", "host=evil.example.invalid;proto=http");
        }
        return await client.SendAsync(request);
    }

    private sealed class RecoveryProvider(bool deliverySucceeds) : HttpMessageHandler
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
            return new HttpResponseMessage(deliverySucceeds ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
            {
                Content = new StringContent(deliverySucceeds ? """{"id":"synthetic-message"}""" : """{"error":"synthetic-provider-diagnostic"}""")
            };
        }

        public Uri ReadResetLink(string recipient)
        {
            Assert.True(!string.IsNullOrEmpty(raw), "Expected synthetic MIME request.");
            using var stream = new MemoryStream(WebEncoders.Base64UrlDecode(raw!));
            var message = MimeMessage.Load(stream);
            Assert.Equal("sender@example.invalid", Assert.Single(message.From.Mailboxes).Address);
            Assert.Equal(recipient, Assert.Single(message.To.Mailboxes).Address);
            Assert.Equal("Reset your BitSprint password", message.Subject);
            var anchor = Assert.Single(Regex.Matches(message.HtmlBody ?? "", "href=\"([^\"]+)\"").Cast<Match>());
            var link = new Uri(WebUtility.HtmlDecode(anchor.Groups[1].Value));
            Assert.True(link.GetLeftPart(UriPartial.Authority) == PublicOrigin, "Expected canonical HTTPS origin.");
            Assert.Equal("/Account/ResetPassword", link.AbsolutePath);
            Assert.True(link.UserInfo.Length == 0 && link.Fragment.Length == 0, "Unexpected credentials or fragment.");
            var query = QueryHelpers.ParseQuery(link.Query);
            Assert.True(query.Count == 1 && query.TryGetValue("code", out var code) && code.Count == 1 && !string.IsNullOrWhiteSpace(code.ToString()), "Expected only one reset code.");
            return link;
        }
    }
}
