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
        using var signedIn = await SignIn(candidate, "TransitionTester");
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        var identityCookie = Cookie(signedIn, ".AspNetCore.Identity.Application");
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

    private static WebApplicationFactory<Program> CreateApp(Store store, OfflineEmailSender sender,
        OfflineCandidateKeys.MemoryRepository keys, bool enabled = true) => new OfflineApp(sender: sender,
        securitySettings: new Dictionary<string, string?>
        {
            ["CandidateAccess:Enabled"] = "true",
            ["CandidateAccess:UsernamePasswordOnly"] = enabled ? "true" : "false",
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
            services.PostConfigure<KeyManagementOptions>(options => options.XmlRepository = keys);
        }));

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

    private static async Task<HttpResponseMessage> Submit(HttpClient client, string path, Dictionary<string, string> fields)
    {
        var html = await client.GetStringAsync(path);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        if (token.Success)
        {
            fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("Origin", Origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }
}
