using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitSprint.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using MimeKit;
using Xunit;
using static BitSprint.IntegrationTests.AccountRequestOfflineTests;

namespace BitSprint.IntegrationTests;

public sealed class ProductionEmailChangeTests
{
    private const string PublicOrigin = "https://bitsprint.example.invalid";
    private const string InternalOrigin = "http://bitsprint.example.invalid";
    private const string Destination = "replacement+test@example.invalid";
    private const string ManagePath = "/Account/Manage/Email";

    [Theory]
    [InlineData(InternalOrigin, true, true)]
    [InlineData(InternalOrigin, true, false)]
    [InlineData(InternalOrigin, false, true)]
    [InlineData(InternalOrigin, false, false)]
    [InlineData(PublicOrigin, true, true)]
    [InlineData(PublicOrigin, true, false)]
    [InlineData(PublicOrigin, false, true)]
    [InlineData(PublicOrigin, false, false)]
    public async Task ManageEmailUsesCanonicalWireLink(string origin, bool replacement, bool deliverySucceeds)
    {
        var fixture = CreateAccount();
        var provider = new ChangeProvider(deliverySucceeds);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateAccountClient(origin);
        await Login(app, client, fixture);
        // An existing authenticated session can have an unconfirmed current address.
        fixture.User.EmailConfirmed = replacement;
        var oldEmail = fixture.User.Email!;
        using var response = await RequestEmail(client, replacement, Destination);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, provider.Refreshes);
        Assert.Equal(1, provider.Sends);
        var link = provider.ReadLink(fixture, replacement, replacement ? Destination : oldEmail);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var success = replacement ? "Confirmation link to change email sent." : "Verification email sent.";
        var failure = replacement ? "Could not send the email change link." : "Could not send the verification email.";
        Assert.Contains(deliverySucceeds ? success : failure, body);
        Assert.DoesNotContain(deliverySucceeds ? failure : success, body);
        Assert.DoesNotContain("synthetic-provider-diagnostic", body);
        Assert.DoesNotContain("synthetic-access", body);
        Assert.DoesNotContain(link.AbsoluteUri, body);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal(oldEmail, fixture.User.Email);
    }

    [Theory]
    [InlineData(true, "STUDENT@EXAMPLE.INVALID")]
    [InlineData(true, "known@example.invalid")]
    [InlineData(false, Destination)]
    public async Task IneligibleManageEmailRequestsDoNotSend(bool replacement, string address)
    {
        var fixture = CreateAccount();
        var provider = new ChangeProvider(true);
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false });
        await Login(app, client, fixture);
        using var response = await RequestEmail(client, replacement, address);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, provider.Refreshes);
        Assert.Equal(0, provider.Sends);
        Assert.Equal(0, fixture.Updates);
        Assert.Equal("student@example.invalid", fixture.User.Email);
    }

    [Fact]
    public async Task DeliveredReplacementLinkRequiresIntendedAccountPostAndPreservesIdentity()
    {
        var fixture = CreateAccount("post");
        var provider = new ChangeProvider(true);
        var id = fixture.User.Id;
        var userName = fixture.User.UserName;
        var normalizedUserName = fixture.User.NormalizedUserName;
        var oldEmail = fixture.User.Email;
        await using var app = new OfflineApp(account: fixture, gmailTransport: provider, publicOrigin: PublicOrigin);
        using var client = app.CreateAccountClient(InternalOrigin);
        await Login(app, client, fixture);
        using var requested = await RequestEmail(client, true, Destination);
        Assert.Equal(HttpStatusCode.OK, requested.StatusCode);
        Assert.Equal(1, provider.Sends);
        var link = provider.ReadLink(fixture, true, Destination);
        using var preview = await client.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Contains("Confirm email change", await preview.Content.ReadAsStringAsync());
        Assert.Equal(0, fixture.Updates);
        Assert.Equal(oldEmail, fixture.User.Email);
        Assert.False(HasApplicationCookie(app, preview));
        using (var anonymous = app.CreateClient(new() { BaseAddress = new Uri(PublicOrigin), AllowAutoRedirect = false }))
        using (var denied = await Post(anonymous, link, new() { ["_handler"] = "confirm-email-change" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal(0, fixture.Updates);
        }
        using var committed = await Post(client, link, new() { ["_handler"] = "confirm-email-change" });
        Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
        Assert.Contains("Your email has been changed.", await committed.Content.ReadAsStringAsync());
        Assert.Equal(1, fixture.Updates);
        Assert.Equal(Destination, fixture.User.Email);
        Assert.Equal(Destination.ToUpperInvariant(), fixture.User.NormalizedEmail);
        Assert.True(fixture.User.EmailConfirmed);
        Assert.Equal(id, fixture.User.Id);
        Assert.Equal(userName, fixture.User.UserName);
        Assert.Equal(normalizedUserName, fixture.User.NormalizedUserName);
        Assert.True(HasApplicationCookie(app, committed));
        using var replay = await Post(client, link, new() { ["_handler"] = "confirm-email-change" });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("This email change link is invalid or expired.", await replay.Content.ReadAsStringAsync());
        Assert.Equal(1, fixture.Updates);
        Assert.Equal(1, provider.Sends);
    }

    private static AccountFixture CreateAccount(string? outcome = null)
    {
        var fixture = new AccountFixture { EmailChangeOutcome = outcome };
        fixture.User.EmailConfirmed = true;
        fixture.User.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(fixture.User, AccountFixture.Password);
        return fixture;
    }

    private static async Task Login(OfflineApp app, HttpClient client, AccountFixture fixture)
    {
        using var response = await Post(client, new Uri(client.BaseAddress!, "/Account/Login"), new()
        {
            ["_handler"] = "login", ["Input.Email"] = fixture.User.Email!, ["Input.Password"] = AccountFixture.Password
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(HasApplicationCookie(app, response));
    }

    private static Task<HttpResponseMessage> RequestEmail(HttpClient client, bool replacement, string address) =>
        Post(client, new Uri(client.BaseAddress!, ManagePath), new()
        {
            ["_handler"] = replacement ? "change-email" : "send-verification",
            ["Input.NewEmail"] = address
        }, forwarded: true);

    private static async Task<HttpResponseMessage> Post(HttpClient client, Uri endpoint, Dictionary<string, string> form, bool forwarded = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", endpoint.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (forwarded)
        {
            request.Headers.Add("X-Forwarded-Host", "evil.example.invalid");
            request.Headers.Add("X-Forwarded-Proto", "http");
            request.Headers.Add("Forwarded", "host=evil.example.invalid;proto=http");
        }
        return await client.SendAsync(request);
    }

    private sealed class ChangeProvider(bool deliverySucceeds) : HttpMessageHandler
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

        public Uri ReadLink(AccountFixture fixture, bool replacement, string recipient)
        {
            Assert.True(!string.IsNullOrEmpty(raw), "Expected synthetic MIME request.");
            using var stream = new MemoryStream(WebEncoders.Base64UrlDecode(raw!));
            var message = MimeMessage.Load(stream);
            Assert.Equal("sender@example.invalid", Assert.Single(message.From.Mailboxes).Address);
            Assert.Equal(recipient, Assert.Single(message.To.Mailboxes).Address);
            Assert.Equal("Confirm your BitSprint account", message.Subject);
            Assert.Contains(replacement ? "Confirm your new email address" : "Confirm your account", message.HtmlBody ?? "");
            var anchor = Assert.Single(Regex.Matches(message.HtmlBody ?? "", "href=\"([^\"]+)\"").Cast<Match>());
            var link = new Uri(WebUtility.HtmlDecode(anchor.Groups[1].Value));
            Assert.True(link.GetLeftPart(UriPartial.Authority) == PublicOrigin, "Expected canonical HTTPS origin.");
            Assert.Equal(replacement ? "/Account/ConfirmEmailChange" : "/Account/ConfirmEmail", link.AbsolutePath);
            Assert.True(link.UserInfo.Length == 0 && link.Fragment.Length == 0, "Unexpected credentials or fragment.");
            var query = QueryHelpers.ParseQuery(link.Query);
            Assert.Equal(replacement ? 3 : 2, query.Count);
            Assert.True(query.TryGetValue("code", out var code) && code.Count == 1 && !string.IsNullOrWhiteSpace(code.ToString()), "Expected one confirmation code.");
            Assert.True(query.TryGetValue("userId", out var userId) && userId.Count == 1 && userId.ToString() == fixture.User.Id, "Expected intended account ID.");
            if (replacement)
                Assert.True(query.TryGetValue("email", out var email) && email.Count == 1 && email.ToString() == recipient, "Expected replacement destination.");
            return link;
        }
    }
}
