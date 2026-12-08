using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class WorkspaceRouteOfflineTests
{
    [Theory]
    [InlineData("/app")]
    [InlineData("/app/work-items")]
    [InlineData("/app/work-items/11111111-1111-1111-1111-111111111111")]
    [InlineData("/app/work-items/not-a-guid")]
    [InlineData("/auth")]
    public async Task AnonymousRequestsToProtectedRoutesRedirectToLogin(string path)
    {
        await using var factory = new WorkspaceOfflineFactory();
        using var client = factory.CreateNoRedirectClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(response.Headers.Location);
        Assert.StartsWith("/Account/Login", response.Headers.Location!.PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DashboardPrerenderAndAnonymousChallengeNeverReadWorkspaceData()
    {
        var contextOpens = 0;
        var faultingFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
        {
            Interlocked.Increment(ref contextOpens);
            return new InvalidOperationException("Dashboard data must load interactively.");
        });
        await using var factory = new WorkspaceOfflineFactory(services =>
        {
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton<IDbContextFactory<PostgresIdentityDbContext>>(faultingFactory);
            services.AddAuthentication(options => options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
        });
        using var anonymous = factory.CreateNoRedirectClient();
        using var challenge = await anonymous.GetAsync("/app");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Assert.StartsWith("/Account/Login", challenge.Headers.Location!.AbsolutePath);
        Assert.DoesNotContain("Dashboard", await challenge.Content.ReadAsStringAsync());

        using var a = factory.CreateAuthenticatedClient("dashboard-owner-a", "same-display-name");
        using var b = factory.CreateAuthenticatedClient("dashboard-owner-b", "same-display-name");
        using var missingClaim = factory.CreateNoRedirectClient();
        missingClaim.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserNameHeader, "same-display-name");
        foreach (var client in new[] { a, b, missingClaim })
        {
            using var response = await client.GetAsync("/app");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Matches(@"<h1[^>]*>Dashboard</h1>", html);
            Assert.DoesNotContain("tasks completed", html);
            Assert.DoesNotContain("A Overdue", html);
            Assert.DoesNotContain("B Overdue", html);
        }

        Assert.Equal(0, contextOpens);
    }

    [Fact]
    public async Task PublicLandingUsesMudBlazorWithoutBootstrapAndExposesNoProtectedData()
    {
        await using var factory = new WorkspaceOfflineFactory();
        using var client = factory.CreateNoRedirectClient();

        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches(@"<link[^>]+href=""[^""]*MudBlazor\.min(\.[A-Za-z0-9_-]+)?\.css""", html);
        Assert.Matches(@"<script[^>]+src=""[^""]*MudBlazor\.min(\.[A-Za-z0-9_-]+)?\.js""", html);
        Assert.DoesNotMatch(@"<link[^>]+href=""[^""]*bootstrap\.min(\.[A-Za-z0-9_-]+)?\.css""", html);
        Assert.Contains("BitSprint", html, StringComparison.Ordinal);
        Assert.Contains("/Account/Login", html, StringComparison.Ordinal);
        Assert.Contains("/Account/Register", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Hello, world!", html, StringComparison.Ordinal);
        Assert.Contains("class=\"site-footer\"", html);
        Assert.Contains("href=\"/privacy\"", html);
        Assert.Contains("href=\"/terms\"", html);
    }

    [Fact]
    public async Task AccountLoginPreservesStaticSsrBootstrapBoundaryWithoutMudBlazorScript()
    {
        await using var factory = new WorkspaceOfflineFactory();
        using var client = factory.CreateNoRedirectClient();

        using var response = await client.GetAsync("/Account/Login");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches(@"<link[^>]+href=""[^""]*bootstrap\.min(\.[A-Za-z0-9_-]+)?\.css""", html);
        Assert.DoesNotMatch(@"<script[^>]+src=""[^""]*MudBlazor\.min(\.[A-Za-z0-9_-]+)?\.js""", html);
        Assert.DoesNotMatch(@"<link[^>]+href=""[^""]*MudBlazor\.min(\.[A-Za-z0-9_-]+)?\.css""", html);
        Assert.DoesNotContain("href=\"counter\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"weather\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"app/work-items\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("class=\"account-brand\" href=\"/\"", html);
        Assert.DoesNotMatch(@"<a[^>]*>\s*(?:<span[^>]*></span>\s*)?Home\s*</a>", html);
        Assert.Contains("class=\"site-footer\"", html);
        Assert.Contains("href=\"/privacy\"", html);
        Assert.Contains("href=\"/terms\"", html);
        Assert.DoesNotContain("Auth Required", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"auth\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("learn.microsoft.com/aspnet/core/", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SignedInRoutesIsolateWorkItemsAndReturnIdenticalHttp404ForCrossUserMissingAndMalformedIds()
    {
        const string ownerA = "route-owner-a";
        const string ownerB = "route-owner-b";

        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(ownerA, ownerB);
        var service = new WorkItemService(store, new TestClock(), NullLogger<WorkItemService>.Instance);
        var createdA = await service.CreateAsync(ownerA, new WorkItemInput("Owner A Secret Capstone", WorkItemType.Project, "Only A should see this", new DateOnly(2026, 12, 11)));
        var createdB = await service.CreateAsync(ownerB, new WorkItemInput("Owner B Lab Work", WorkItemType.Assignment, "Only B should see this", null));
        Assert.True(createdA.Succeeded);
        Assert.True(createdB.Succeeded);

        await using var factory = new WorkspaceOfflineFactory(services =>
        {
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton<IDbContextFactory<PostgresIdentityDbContext>>(store);
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
        });

        using var clientA = factory.CreateAuthenticatedClient(ownerA, "student_a");
        using var clientB = factory.CreateAuthenticatedClient(ownerB, "student_b");

        using var dashboard = await clientA.GetAsync("/app");
        Assert.True(dashboard.StatusCode == HttpStatusCode.OK,
            $"Expected dashboard HTTP 200, got {dashboard.StatusCode} to {dashboard.Headers.Location}.");
        var dashboardHtml = await dashboard.Content.ReadAsStringAsync();
        Assert.Matches(@"<h1[^>]*>Dashboard</h1>", dashboardHtml);
        Assert.Contains("Toggle navigation menu", dashboardHtml);
        Assert.Contains("Work Items", dashboardHtml);
        Assert.Contains("shell-username", dashboardHtml);
        Assert.Contains("student_a", dashboardHtml);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(dashboardHtml, "href=\"/Account/Manage\""));
        Assert.DoesNotContain("Account (student_a)", dashboardHtml);
        Assert.DoesNotMatch(@"<a[^>]*>\s*Home\s*</a>", dashboardHtml);
        Assert.Contains("class=\"site-footer\"", dashboardHtml);
        Assert.Contains("href=\"/privacy\"", dashboardHtml);
        Assert.Contains("href=\"/terms\"", dashboardHtml);

        // /auth preserves Feature 001 route and inherits MudBlazor shell
        using var authPage = await clientA.GetAsync("/auth");
        var authHtml = await authPage.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, authPage.StatusCode);
        Assert.Contains("student_a", authHtml, StringComparison.Ordinal);
        Assert.Matches(@"<link[^>]+href=""[^""]*MudBlazor\.min(\.[A-Za-z0-9_-]+)?\.css""", authHtml);

        // Owner A sees only A's items on list and detail, and WorkspaceLayout renders Logout POST form with antiforgery token
        using var listA = await clientA.GetAsync("/app/work-items");
        var listAHtml = await listA.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, listA.StatusCode);
        Assert.Contains("Owner A Secret Capstone", listAHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Owner B Lab Work", listAHtml, StringComparison.Ordinal);
        Assert.Matches(@"<form[^>]+action=""Account/Logout""[^>]+method=""post""[^>]+data-enhance=""false""", listAHtml);
        Assert.Contains("name=\"__RequestVerificationToken\"", listAHtml, StringComparison.Ordinal);

        // Delete a second item owned by B to verify already-deleted HTTP 404 parity from the same session
        var deletedB = await service.CreateAsync(ownerB, new WorkItemInput("Deleted Item B", WorkItemType.Assignment, null, null));
        Assert.True(deletedB.Succeeded);
        Assert.True((await service.DeleteAsync(ownerB, deletedB.Value!.Id)).Succeeded);

        using var detailA = await clientA.GetAsync($"/app/work-items/{createdA.Value!.Id}");
        var detailAHtml = await detailA.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, detailA.StatusCode);
        Assert.Contains("Owner A Secret Capstone", detailAHtml, StringComparison.Ordinal);
        Assert.Contains("Only A should see this", detailAHtml, StringComparison.Ordinal);

        // Owner B requesting A's ID, a nonexistent GUID, an already-deleted ID, and a malformed ID all return identical HTTP 404 without leaking A's details
        var missingGuid = Guid.NewGuid();
        string? baselineNotFoundBody = null;
        foreach (var path in new[]
        {
            $"/app/work-items/{createdA.Value.Id}",
            $"/app/work-items/{missingGuid}",
            $"/app/work-items/{deletedB.Value.Id}",
            "/app/work-items/not-a-guid",
        })
        {
            using var deniedResponse = await clientB.GetAsync(path);
            var deniedHtml = await deniedResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, deniedResponse.StatusCode);
            Assert.Contains("Not Found", deniedHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("Owner A Secret Capstone", deniedHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("Only A should see this", deniedHtml, StringComparison.Ordinal);
            var normalizedDeniedHtml = System.Text.RegularExpressions.Regex.Replace(
                deniedHtml,
                @"<!--Blazor.*?-->",
                "<!--Blazor:<descriptor>-->");
            normalizedDeniedHtml = System.Text.RegularExpressions.Regex.Replace(
                normalizedDeniedHtml,
                @"(<input[^>]*name=""__RequestVerificationToken""[^>]*\bvalue="")[^""]*("")",
                "$1<token>$2");
            baselineNotFoundBody ??= normalizedDeniedHtml;
            Assert.Equal(baselineNotFoundBody, normalizedDeniedHtml);
        }
    }

    [Fact]
    public async Task SignedInRoutesShowRecoverableErrorWithoutLeakingSecretsWhenStorageFails()
    {
        const string ownerA = "route-outage-owner";
        var faultingFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
            new Npgsql.NpgsqlException("Host=secret-db.internal;Password=super-secret-db-pass"));

        await using var factory = new WorkspaceOfflineFactory(services =>
        {
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton<IDbContextFactory<PostgresIdentityDbContext>>(faultingFactory);
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
        });

        using var client = factory.CreateAuthenticatedClient(ownerA, "outage_user");

        foreach (var path in new[] { "/app/work-items", $"/app/work-items/{Guid.NewGuid()}" })
        {
            using var response = await client.GetAsync(path);
            var html = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("could not reach the database", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Your workspace is empty", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-db.internal", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("super-secret-db-pass", html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task WorkItemsListRendersMilestoneCountsOnProjectCardsOnly()
    {
        const string owner = "card-milestone-owner";
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(owner);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(owner, new WorkItemInput("Project With Milestones", WorkItemType.Project, null, null))).Value!;
        _ = (await workItems.CreateAsync(owner, new WorkItemInput("Standalone Assignment", WorkItemType.Assignment, null, null))).Value!;
        var m1 = (await milestones.CreateAsync(owner, project.Id, new MilestoneInput("M1", new DateOnly(2026, 12, 9)))).Value!;
        Assert.True((await milestones.CreateAsync(owner, project.Id, new MilestoneInput("M2", new DateOnly(2026, 12, 11)))).Succeeded);
        Assert.True((await milestones.SetCompletionAsync(owner, project.Id, m1.Id, true)).Succeeded);

        await using var factory = new WorkspaceOfflineFactory(services =>
        {
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton<IDbContextFactory<PostgresIdentityDbContext>>(store);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
        });

        using var client = factory.CreateAuthenticatedClient(owner, "student_m");
        using var response = await client.GetAsync("/app/work-items");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-testid=\"card-milestone-counts\"", html, StringComparison.Ordinal);
        Assert.Contains("1/2 milestones", html, StringComparison.Ordinal);

        // Exactly one card-milestone-counts element (Project card only; Assignment card has none).
        var countOccurrences = html.Split("data-testid=\"card-milestone-counts\"").Length - 1;
        Assert.Equal(1, countOccurrences);
    }

    internal sealed class TestHeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestWorkspaceAuth";
        public const string UserIdHeader = "X-Test-UserId";
        public const string UserNameHeader = "X-Test-UserName";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var userId = Request.Headers[UserIdHeader].ToString();
            var userName = Request.Headers[UserNameHeader].ToString();
            if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(userName))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(userName) ? userId : userName)],
                SchemeName);
            if (!string.IsNullOrWhiteSpace(userId))
            {
                identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId));
            }

            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    internal sealed class WorkspaceOfflineFactory : WebApplicationFactory<Program>
    {
        private readonly Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configureTestServices;

        public WorkspaceOfflineFactory(
            Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configureTestServices = null)
        {
            this.configureTestServices = configureTestServices;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:BitSprintPostgres"] =
                        "Host=bitsprint-offline.invalid;Port=5432;Database=offline;Username=offline;Password=offline;" +
                        "SSL Mode=VerifyFull;Timeout=1;Command Timeout=1;Maximum Pool Size=1"
                }));

            if (configureTestServices is not null)
            {
                builder.ConfigureServices(configureTestServices);
            }
        }

        public HttpClient CreateNoRedirectClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });

        public HttpClient CreateAuthenticatedClient(string userId, string userName)
        {
            var client = CreateNoRedirectClient();
            client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserIdHeader, userId);
            client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserNameHeader, userName);
            return client;
        }
    }
}
