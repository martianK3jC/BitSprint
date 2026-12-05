using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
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

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> form)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("Origin", Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class OfflineApp : WebApplicationFactory<Program>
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
                services.AddScoped<IUserStore<ApplicationUser>, OfflineUserStore>();
            });
        }
    }

    private sealed class OfflineUserStore(PostgresIdentityDbContext context) : UserStore<ApplicationUser>(context)
    {
        public override Task<ApplicationUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default) =>
            Task.FromResult<ApplicationUser?>(normalizedEmail == "KNOWN@EXAMPLE.INVALID" ? KnownUser : null);

        public override Task<IList<UserPasskeyInfo>> GetPasskeysAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<UserPasskeyInfo>>(user.Id == KnownUser.Id
                ? [new(KnownCredentialId, [], DateTimeOffset.UnixEpoch, 0, ["usb"], true, false, false, [], [])]
                : []);

        public override Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An invalid signup must stop before looking up the username.");

        public override Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This test store must never persist an account.");
    }
}
