using System.Net;
using System.Reflection;
using System.Security.Claims;
using BitSprint.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Xunit;
using AccountFixture = BitSprint.IntegrationTests.FoundationTestHost.AccountFixture;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class AccountIsolationTests : IAsyncLifetime
{
    private const string RegisterPath = "/Account/Register";
    private const string LoginPath = "/Account/Login?returnUrl=%2Fauth";

    private readonly CaptureEmailSender mail = new();
    private readonly string password = $"P!{Guid.NewGuid():N}z9";
    private FoundationTestHost host = null!;

    public async Task InitializeAsync()
    {
        host = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(mail);
        });
    }

    public Task DisposeAsync() => host is null ? Task.CompletedTask : host.DisposeAsync().AsTask();

    [Fact]
    public async Task AnonymousAndSignedOutSessionsAreDeniedProtectedAccountSurfaces()
    {
        using var anonymous = host.CreateClient();
        foreach (var protectedPath in new[]
        {
            "/auth",
            "/Account/Manage",
            "/Account/Manage/Email",
            "/Account/Manage/PersonalData",
            "/Account/Manage/ChangePassword",
            "/Account/Manage/Passkeys",
        })
        {
            using var response = await anonymous.GetAsync(protectedPath);
            AssertRedirectToLogin(response, protectedPath);
        }

        foreach (var (postPath, form) in new (string, Dictionary<string, string>)[]
        {
            ("/Account/Manage", new() { ["_handler"] = "profile", ["Input.PhoneNumber"] = "555-0100" }),
            ("/Account/Manage/DownloadPersonalData", new()),
            ("/Account/PasskeyCreationOptions", new()),
        })
        {
            using var response = await PostFormAsync(anonymous, postPath, form);
            AssertRedirectToLogin(response, postPath);
        }

        var account = host.NewAccount();
        using var client = host.CreateClient();
        await RegisterConfirmAndSignInAsync(client, account);

        using var authBeforeLogout = await client.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, authBeforeLogout.StatusCode);
        Assert.Contains(account.Alias, await authBeforeLogout.Content.ReadAsStringAsync());

        // Cross-site auth POSTs must be rejected and leave the current session intact.
        foreach (var (postPath, form) in new (string, Dictionary<string, string>)[]
        {
            ("/Account/Logout", new() { ["returnUrl"] = "" }),
            ("/Account/Manage", new() { ["_handler"] = "profile", ["Input.PhoneNumber"] = "555-0188" }),
            ("/Account/Manage/DownloadPersonalData", new()),
            ("/Account/PasskeyCreationOptions", new()),
        })
        {
            using var crossSite = new HttpRequestMessage(HttpMethod.Post, postPath) { Content = new FormUrlEncodedContent(form) };
            crossSite.Headers.Add("Origin", "https://evil.example");
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var rejected = await client.SendAsync(crossSite);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }

        using var stillSignedIn = await client.GetAsync("/auth");
        Assert.Equal(HttpStatusCode.OK, stillSignedIn.StatusCode);

        // Same-origin logout ends the session and blocks subsequent protected access.
        using var logout = await PostFormAsync(client, "/Account/Logout", new() { ["returnUrl"] = "" });
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/", logout.Headers.Location?.ToString());

        foreach (var protectedPath in new[] { "/auth", "/Account/Manage", "/Account/Manage/Email" })
        {
            using var afterLogout = await client.GetAsync(protectedPath);
            AssertRedirectToLogin(afterLogout, $"post-logout {protectedPath}");
        }

        using var postLogoutDownload = await PostFormAsync(client, "/Account/Manage/DownloadPersonalData", new());
        AssertRedirectToLogin(postLogoutDownload, "post-logout /Account/Manage/DownloadPersonalData");
    }

    [Fact]
    public async Task SeparateAccountsStayIsolatedAcrossReadsUpdatesEmailChangeAndLogout()
    {
        var accountA = host.NewAccount();
        var accountB = host.NewAccount();
        var newEmailA = host.NewEmailAddress();
        const string phoneA = "555-0101";
        const string updatedPhoneA = "555-0199";
        const string phoneB = "555-0202";

        using var clientA = host.CreateClient();
        using var clientB = host.CreateClient();

        var stateA = await RegisterConfirmAndSignInAsync(clientA, accountA);
        var stateB = await RegisterConfirmAndSignInAsync(clientB, accountB);
        Assert.NotEqual(stateA.Id, stateB.Id);

        // Set distinct synthetic profile markers on each account.
        using (var setA = await PostFormAsync(clientA, "/Account/Manage", new()
        {
            ["_handler"] = "profile",
            ["Input.PhoneNumber"] = phoneA,
        }))
        {
            Assert.Equal(HttpStatusCode.Redirect, setA.StatusCode);
        }

        using (var setB = await PostFormAsync(clientB, "/Account/Manage", new()
        {
            ["_handler"] = "profile",
            ["Input.PhoneNumber"] = phoneB,
        }))
        {
            Assert.Equal(HttpStatusCode.Redirect, setB.StatusCode);
        }

        // Owner-only reads on /auth, /Account/Manage, /Account/Manage/Email, and DownloadPersonalData.
        await AssertOwnerOnlyReadsAsync(clientA, stateA, phoneA, stateB, phoneB);
        await AssertOwnerOnlyReadsAsync(clientB, stateB, phoneB, stateA, phoneA);

        // Caller-supplied identifiers cannot read or mutate the other account.
        using (var forgedManageGet = await clientA.GetAsync($"/Account/Manage?userId={Uri.EscapeDataString(stateB.Id)}"))
        {
            Assert.Equal(HttpStatusCode.OK, forgedManageGet.StatusCode);
            var html = await forgedManageGet.Content.ReadAsStringAsync();
            Assert.Contains(stateA.Alias!, html);
            Assert.Contains(phoneA, html);
            Assert.DoesNotContain(stateB.Alias!, html);
            Assert.DoesNotContain(phoneB, html);
        }

        using (var forgedManagePost = await PostFormAsync(clientA, $"/Account/Manage?userId={Uri.EscapeDataString(stateB.Id)}", new()
        {
            ["_handler"] = "profile",
            ["userId"] = stateB.Id,
            ["Input.UserId"] = stateB.Id,
            ["Input.UserName"] = stateB.Alias!,
            ["Input.PhoneNumber"] = updatedPhoneA,
        }))
        {
            Assert.Equal(HttpStatusCode.Redirect, forgedManagePost.StatusCode);
        }

        using (var forgedDownload = await PostFormAsync(clientA, $"/Account/Manage/DownloadPersonalData?userId={Uri.EscapeDataString(stateB.Id)}", new()
        {
            ["userId"] = stateB.Id,
        }))
        {
            Assert.Equal(HttpStatusCode.OK, forgedDownload.StatusCode);
            var payload = await forgedDownload.Content.ReadAsStringAsync();
            Assert.Contains(stateA.Alias!, payload);
            Assert.Contains(updatedPhoneA, payload);
            Assert.DoesNotContain(stateB.Alias!, payload);
            Assert.DoesNotContain(stateB.Email!, payload);
            Assert.DoesNotContain(phoneB, payload);
        }

        var persistedAAfterUpdate = await GetAccountByIdAsync(host.Services, stateA.Id);
        var persistedBAfterUpdate = await GetAccountByIdAsync(host.Services, stateB.Id);
        Assert.True(persistedAAfterUpdate == stateA with { PhoneNumber = updatedPhoneA },
            "Account A update did not stay scoped to Account A.");
        Assert.True(persistedBAfterUpdate == stateB with { PhoneNumber = phoneB },
            "Account B state changed after Account A forged-identifier request.");

        // Email-change subject isolation: Account B cannot confirm Account A's email-change link.
        using (var requestChangeA = await PostFormAsync(clientA, "/Account/Manage/Email", new()
        {
            ["_handler"] = "change-email",
            ["Input.NewEmail"] = newEmailA,
        }))
        {
            Assert.Equal(HttpStatusCode.OK, requestChangeA.StatusCode);
            Assert.Contains("Confirmation link to change email sent.", await requestChangeA.Content.ReadAsStringAsync());
        }

        var changeLinkA = mail.LastChangeLink;
        Assert.NotNull(changeLinkA);

        using (var crossAccountGet = await clientB.GetAsync(changeLinkA.PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, crossAccountGet.StatusCode);
            var html = await crossAccountGet.Content.ReadAsStringAsync();
            Assert.Contains("alert-danger", html);
            Assert.Contains("This email change link is invalid or expired.", html);
            Assert.DoesNotContain("confirm-email-change", html);
        }

        using (var crossAccountConfirm = await PostFormAsync(clientB, changeLinkA.PathAndQuery, new()
        {
            ["_handler"] = "confirm-email-change",
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, crossAccountConfirm.StatusCode);
        }

        var stateAAfterCrossAttempt = await GetAccountByIdAsync(host.Services, stateA.Id);
        var stateBAfterCrossAttempt = await GetAccountByIdAsync(host.Services, stateB.Id);
        Assert.True(stateAAfterCrossAttempt == stateA with { PhoneNumber = updatedPhoneA },
            "Account A email changed after Account B attempted cross-account confirmation.");
        Assert.True(stateBAfterCrossAttempt == stateB with { PhoneNumber = phoneB },
            "Account B changed after cross-account email-change attempt.");

        // Account A can still confirm its own link, preserving its stable ID and permanent alias.
        using (var ownerConfirm = await PostFormAsync(clientA, changeLinkA.PathAndQuery, new()
        {
            ["_handler"] = "confirm-email-change",
        }))
        {
            Assert.Equal(HttpStatusCode.OK, ownerConfirm.StatusCode);
            Assert.Contains("Your email has been changed.", await ownerConfirm.Content.ReadAsStringAsync());
        }

        var stateAAfterOwnerConfirm = await GetAccountByIdAsync(host.Services, stateA.Id);
        var stateBAfterOwnerConfirm = await GetAccountByIdAsync(host.Services, stateB.Id);
        Assert.True(stateAAfterOwnerConfirm == stateA with
            {
                Email = newEmailA,
                NormalizedEmail = newEmailA.ToUpperInvariant(),
                PhoneNumber = updatedPhoneA,
            },
            "Account A did not preserve stable ID and alias across owner-confirmed email change.");
        Assert.True(stateBAfterOwnerConfirm == stateB with { PhoneNumber = phoneB },
            "Account B changed after Account A confirmed its email change.");

        // Current-session logout boundary: logging out Account A leaves Account B signed in.
        using (var logoutA = await PostFormAsync(clientA, "/Account/Logout", new() { ["returnUrl"] = "" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, logoutA.StatusCode);
        }

        using (var authAAfterLogout = await clientA.GetAsync("/auth"))
        {
            AssertRedirectToLogin(authAAfterLogout, "Account A /auth after logout");
        }

        using (var authBStillActive = await clientB.GetAsync("/auth"))
        {
            Assert.Equal(HttpStatusCode.OK, authBStillActive.StatusCode);
            var html = await authBStillActive.Content.ReadAsStringAsync();
            Assert.Contains(stateB.Alias!, html);
            Assert.DoesNotContain(stateA.Alias!, html);
        }

        using (var manageBStillActive = await clientB.GetAsync("/Account/Manage"))
        {
            Assert.Equal(HttpStatusCode.OK, manageBStillActive.StatusCode);
            var html = await manageBStillActive.Content.ReadAsStringAsync();
            Assert.Contains(phoneB, html);
            Assert.DoesNotContain(updatedPhoneA, html);
        }
    }

    [Fact]
    public async Task SecurityStampRevalidationEnforcesLiveStampRotationAndFailsClosedDuringStorageOutage()
    {
        var account = host.NewAccount();
        using var client = host.CreateClient();
        var state = await RegisterConfirmAndSignInAsync(client, account);

        var principal = await BuildPrincipalForCurrentStampAsync(host.Services, state.Id);
        Assert.True(await InvokeRevalidationAsync(host.Services, principal),
            "Expected active principal with matching PostgreSQL security stamp to revalidate.");

        // Rotate ApplicationUser.SecurityStamp in PostgreSQL; fresh scoped revalidation must reject the stale principal.
        await using (var rotateScope = host.Services.CreateAsyncScope())
        {
            var users = rotateScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var persisted = await users.FindByIdAsync(state.Id);
            Assert.NotNull(persisted);
            var rotateResult = await users.UpdateSecurityStampAsync(persisted);
            Assert.True(rotateResult.Succeeded, "Expected UpdateSecurityStampAsync to succeed.");
        }

        Assert.False(await InvokeRevalidationAsync(host.Services, principal),
            "Expected stale principal to fail revalidation after security-stamp rotation.");

        // Refresh principal with the new stamp, then verify storage outage fails closed without throwing.
        var rotatedPrincipal = await BuildPrincipalForCurrentStampAsync(host.Services, state.Id);
        Assert.True(await InvokeRevalidationAsync(host.Services, rotatedPrincipal),
            "Expected principal with rotated security stamp to revalidate.");

        await host.WithStorageUnavailableAsync(async (_, outageServices) =>
        {
            Assert.False(await InvokeRevalidationAsync(outageServices, rotatedPrincipal),
                "Expected revalidation to fail closed during a PostgreSQL outage.");
        });
    }

    private async Task<AccountState> RegisterConfirmAndSignInAsync(HttpClient client, AccountFixture fixture)
    {
        var linkIndex = mail.ConfirmationLinks.Count;
        host.TrackSignup(fixture);
        using var reg = await PostFormAsync(client, RegisterPath, new()
        {
            ["_handler"] = "register",
            ["Input.Email"] = fixture.Email,
            ["Input.UserName"] = fixture.Alias,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = password,
        });
        Assert.Equal(HttpStatusCode.Redirect, reg.StatusCode);

        var confirmLink = mail.ConfirmationLinks[linkIndex];
        using var confirm = await client.GetAsync(confirmLink.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("Account confirmed", await confirm.Content.ReadAsStringAsync());

        using var login = await PostFormAsync(client, LoginPath, new()
        {
            ["_handler"] = "login",
            ["Input.Email"] = fixture.Email,
            ["Input.Password"] = password,
        });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.True(HasApplicationCookie(host.Services, login));

        var saved = await GetAccountByEmailAsync(host.Services, fixture.Email);
        Assert.NotNull(saved);
        Assert.True(saved.Confirmed);
        return saved;
    }

    private static async Task AssertOwnerOnlyReadsAsync(
        HttpClient ownerClient,
        AccountState owner,
        string ownerPhone,
        AccountState other,
        string otherPhone)
    {
        using (var auth = await ownerClient.GetAsync("/auth"))
        {
            Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
            var html = await auth.Content.ReadAsStringAsync();
            Assert.Contains(owner.Alias!, html);
            Assert.DoesNotContain(other.Alias!, html);
        }

        using (var manage = await ownerClient.GetAsync("/Account/Manage"))
        {
            Assert.Equal(HttpStatusCode.OK, manage.StatusCode);
            var html = await manage.Content.ReadAsStringAsync();
            Assert.Contains(owner.Alias!, html);
            Assert.Contains(ownerPhone, html);
            Assert.DoesNotContain(other.Alias!, html);
            Assert.DoesNotContain(otherPhone, html);
        }

        using (var emailPage = await ownerClient.GetAsync("/Account/Manage/Email"))
        {
            Assert.Equal(HttpStatusCode.OK, emailPage.StatusCode);
            var html = await emailPage.Content.ReadAsStringAsync();
            Assert.Contains(owner.Email!, html);
            Assert.DoesNotContain(other.Email!, html);
        }

        using (var download = await PostFormAsync(ownerClient, "/Account/Manage/DownloadPersonalData", new()))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var json = await download.Content.ReadAsStringAsync();
            Assert.Contains(owner.Alias!, json);
            Assert.Contains(owner.Email!, json);
            Assert.Contains(ownerPhone, json);
            Assert.DoesNotContain(other.Alias!, json);
            Assert.DoesNotContain(other.Email!, json);
            Assert.DoesNotContain(otherPhone, json);
        }
    }

    private static void AssertRedirectToLogin(HttpResponseMessage response, string label)
    {
        Assert.True(response.StatusCode == HttpStatusCode.Redirect,
            $"Expected 302 redirect to login for {label}, got {(int)response.StatusCode}.");
        var location = response.Headers.Location?.ToString() ?? "";
        Assert.Contains("/Account/Login", location, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string path, Dictionary<string, string> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Add("Origin", "https://localhost");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private static async Task<ClaimsPrincipal> BuildPrincipalForCurrentStampAsync(IServiceProvider services, string userId)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var user = await users.FindByIdAsync(userId);
        Assert.NotNull(user);
        var stamp = await users.GetSecurityStampAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(stamp));

        return new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(options.ClaimsIdentity.UserIdClaimType, user.Id),
            new Claim(options.ClaimsIdentity.UserNameClaimType, user.UserName!),
            new Claim(options.ClaimsIdentity.SecurityStampClaimType, stamp),
        ], IdentityConstants.ApplicationScheme));
    }

    private static async Task<bool> InvokeRevalidationAsync(IServiceProvider services, ClaimsPrincipal principal)
    {
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        Assert.Equal("IdentityRevalidatingAuthenticationStateProvider", provider.GetType().Name);
        var validateMethod = typeof(RevalidatingServerAuthenticationStateProvider)
            .GetMethod("ValidateAuthenticationStateAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(validateMethod);
        return await (Task<bool>)validateMethod!.Invoke(provider, [new AuthenticationState(principal), CancellationToken.None])!;
    }

    private static bool HasApplicationCookie(IServiceProvider services, HttpResponseMessage response)
    {
        var cookieName = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme).Cookie.Name;
        return response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(value => SetCookieHeaderValue.Parse(value).Name.Value == cookieName);
    }

    private static async Task<AccountState?> GetAccountByEmailAsync(IServiceProvider services, string email)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByEmailAsync(email);
        return ToState(user);
    }

    private static async Task<AccountState?> GetAccountByIdAsync(IServiceProvider services, string userId)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId);
        return ToState(user);
    }

    private static AccountState? ToState(ApplicationUser? user) =>
        user is null ? null : new(user.Id, user.Email, user.UserName, user.NormalizedUserName,
            user.NormalizedEmail, user.EmailConfirmed, user.PhoneNumber);

    private sealed record AccountState(
        string Id, string? Email, string? Alias, string? NormalizedAlias, string? NormalizedEmail, bool Confirmed, string? PhoneNumber);

    private sealed class CaptureEmailSender : IEmailSender<ApplicationUser>
    {
        public List<Uri> ConfirmationLinks { get; } = [];
        public Uri? LastChangeLink { get; private set; }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            var uri = new Uri(WebUtility.HtmlDecode(confirmationLink));
            if (uri.AbsolutePath.EndsWith("/ConfirmEmailChange", StringComparison.OrdinalIgnoreCase))
            {
                LastChangeLink = uri;
            }
            else
            {
                ConfirmationLinks.Add(uri);
            }

            return Task.CompletedTask;
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
    }
}
