using System.Data.Common;
using System.Diagnostics;
using System.Net;
using BitSprint.Data;
using BitSprint.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;
using CapturingLoggerProvider = BitSprint.IntegrationTests.AccountRequestOfflineTests.CapturingLoggerProvider;
using Store = BitSprint.IntegrationTests.WorkItemServiceOfflineTests.InMemoryWorkItemStore;

namespace BitSprint.IntegrationTests;

public sealed class DashboardBrowserOfflineTests
{
    internal const string OwnerA = "dashboard-owner-a";
    internal const string OwnerB = "dashboard-owner-b";
    internal const string EmptyOwner = "dashboard-empty";
    private const string Password = "Offline.Test-Password1";
    private const string StorageDiagnostic = "Synthetic dashboard storage diagnostic";
    internal static readonly DateOnly Today = new(2026, 12, 7);
    internal static readonly DateTimeOffset UtcNow = new(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);

    [OfflineBrowserFact]
    public async Task CalendarSelectsManilaToday()
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB, EmptyOwner);
        await SeedAsync(store);
        await RunBrowserAsync(store, "calendar");
        await using var db = store.CreateDbContext();
        Assert.Equal(Today, (await db.WorkItems.SingleAsync(x => x.Title == "Calendar probe project")).DueDate);
        Assert.Equal(Today, (await db.TaskItems.SingleAsync(x => x.Title == "Calendar probe task")).DueDate);
        Assert.Equal(Today, (await db.Milestones.SingleAsync(x => x.Title == "Calendar probe milestone")).TargetDate);
    }

    [OfflineBrowserFact]
    public async Task DeadlineTimesRoundTripThroughChromium()
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB, EmptyOwner);
        await SeedAsync(store);
        await RunBrowserAsync(store, "deadline-times");
        await using var db = store.CreateDbContext();
        var project = await db.WorkItems.SingleAsync(x => x.Title == "Calendar probe project");
        var task = await db.TaskItems.SingleAsync(x => x.Title == "Calendar probe task");
        var milestone = await db.Milestones.SingleAsync(x => x.Title == "Calendar probe milestone");
        Assert.Equal(Today, project.DueDate);
        Assert.Equal(new TimeOnly(17, 30), project.DueTime);
        Assert.Equal(Today, task.DueDate);
        Assert.Equal(new TimeOnly(0, 5), task.DueTime);
        Assert.Equal(Today, milestone.TargetDate);
        Assert.Equal(new TimeOnly(12, 0), milestone.TargetTime);
    }

    [OfflineBrowserFact]
    public async Task ResponsiveScreensFitNarrowViewports()
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB, EmptyOwner);
        await SeedAsync(store);
        await RunBrowserAsync(store, "responsive");
    }

    [OfflineBrowserFact]
    public async Task DashboardReflectsSavedChanges()
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB, EmptyOwner);
        await SeedAsync(store);
        await RunBrowserAsync(store, "summary");
    }

    [OfflineBrowserFact]
    public async Task MissingOwnerClaimIsDeniedWithoutAnInteractiveContextRead()
    {
        await using var store = await Store.CreateAsync(OwnerA);
        var attempts = 0;
        var faultingFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
        {
            Interlocked.Increment(ref attempts);
            return new InvalidOperationException("Dashboard should deny an identity without an owner ID.");
        });
        await RunBrowserAsync(store, "missing-claim", faultingFactory);
        Assert.Equal(0, attempts);
    }

    [OfflineBrowserFact]
    public Task StorageFailureOffersKeyboardRetryOnDesktop() => VerifyRecoveryAsync("recover");

    [OfflineBrowserFact]
    public Task StorageFailureOffersKeyboardRetryOnPhone() => VerifyRecoveryAsync("recover-phone");

    [OfflineBrowserFact]
    public async Task NavigationCancelsAReadInProgress()
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB);
        await SeedAsync(store);
        var controlled = new ControlledDashboardFactory(store);
        await RunBrowserAsync(store, "cancel", controlled);
        Assert.True(controlled.Canceled.Task.IsCompletedSuccessfully, "Leaving the dashboard must cancel its in-flight read.");
        // Dashboard (canceled), Work Items (list), then Dashboard (fresh read).
        // Both services use this fixture's shared context factory.
        Assert.Equal(3, controlled.Attempts);
        Assert.Equal(0, controlled.QueryFailures);
    }

    private static async Task VerifyRecoveryAsync(string scenario)
    {
        await using var store = await Store.CreateAsync(OwnerA, OwnerB);
        await SeedAsync(store);
        var controlled = new ControlledDashboardFactory(store);
        using var logs = new CapturingLoggerProvider();
        await RunBrowserAsync(store, scenario, controlled, logs);
        Assert.Equal(1, controlled.QueryFailures);
        Assert.True(controlled.Attempts >= 2, "Retry must open a fresh dashboard context.");
        Assert.Single(logs.Messages, message =>
            message.TrimEnd() == "BitSprint.Services.DashboardService: Dashboard lookup failed due to a storage error (NpgsqlException).");
        Assert.DoesNotContain(logs.Messages, message => message.Contains(StorageDiagnostic, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("Failed executing DbCommand", StringComparison.Ordinal));
    }

    internal static async Task SeedAsync(Store store)
    {
        await using var db = store.CreateDbContext();
        var hasher = new PasswordHasher<ApplicationUser>();
        foreach (var user in await db.Users.ToListAsync())
        {
            user.PasswordHash = hasher.HashPassword(user, Password);
            user.SecurityStamp = Guid.NewGuid().ToString();
        }

        var aFirst = Project(OwnerA, "A Capstone");
        var aSecond = Project(OwnerA, new string('A', 96));
        var bProject = Project(OwnerB, "B Studio");
        db.WorkItems.AddRange(aFirst, aSecond, bProject, new WorkItem
        {
            Id = Guid.NewGuid(), OwnerId = OwnerA, Title = "A Dated Assignment",
            Type = WorkItemType.Assignment, DueDate = Today.AddDays(-1),
            CreatedAtUtc = UtcNow, UpdatedAtUtc = UtcNow,
        });
        db.TaskItems.AddRange(
            Task(aFirst, "A Finished", -2, WorkTaskStatus.Done),
            Task(aSecond, "A Overdue", -1),
            Task(aSecond, "A Today", 0, WorkTaskStatus.InProgress),
            Task(aSecond, "A Soon", 3),
            Task(bProject, "B Overdue", -1),
            Task(bProject, "B Upcoming", 5),
            Task(bProject, "B Undated", null));
        db.Milestones.AddRange(
            Milestone(aFirst, "A Finished Milestone", true),
            Milestone(aSecond, "A Open Milestone"),
            Milestone(bProject, "B Open Milestone"));
        await db.SaveChangesAsync();
    }

    internal static WorkItem Project(string owner, string title) => new()
    {
        Id = Guid.NewGuid(), OwnerId = owner, Title = title,
        CreatedAtUtc = UtcNow, UpdatedAtUtc = UtcNow,
    };

    internal static TaskItem Task(WorkItem parent, string title, int? offset, WorkTaskStatus status = WorkTaskStatus.ToDo) => new()
    {
        Id = Guid.NewGuid(), WorkItem = parent, Title = title, Status = status,
        DueDate = offset is int day ? Today.AddDays(day) : null,
        CompletedAtUtc = status == WorkTaskStatus.Done ? UtcNow : null,
        CreatedAtUtc = UtcNow, UpdatedAtUtc = UtcNow,
    };

    internal static Milestone Milestone(WorkItem parent, string title, bool complete = false) => new()
    {
        Id = Guid.NewGuid(), WorkItem = parent, Title = title, TargetDate = Today.AddDays(-1),
        IsCompleted = complete, CompletedAtUtc = complete ? UtcNow : null, CreatedAtUtc = UtcNow,
    };

    private static async Task RunBrowserAsync(
        Store store,
        string scenario,
        IDbContextFactory<PostgresIdentityDbContext>? dashboardFactory = null,
        CapturingLoggerProvider? logs = null)
    {
        var controlled = dashboardFactory as ControlledDashboardFactory;
        await using var app = new WorkspaceRouteOfflineTests.WorkspaceOfflineFactory(services =>
        {
            services.RemoveAll<PostgresIdentityDbContext>();
            services.AddScoped(_ => store.CreateDbContext());
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton(dashboardFactory ?? store);
            if (logs is not null)
            {
                services.AddLogging(logging => logging.ClearProviders().AddProvider(logs));
            }
            if (scenario == "missing-claim")
            {
                const string scheme = WorkspaceRouteOfflineTests.TestHeaderAuthHandler.SchemeName;
                services.AddAuthentication(options => options.DefaultAuthenticateScheme = scheme)
                    .AddScheme<AuthenticationSchemeOptions, WorkspaceRouteOfflineTests.TestHeaderAuthHandler>(scheme, _ => { });
            }

            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new TestClock(UtcNow));
        });
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = app.CreateClient();
        var root = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        if (controlled is not null)
        {
            controlled.LoggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        }
        var browser = new ProcessStartInfo("node")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = controlled is not null,
            RedirectStandardInput = controlled is not null,
        };
        browser.ArgumentList.Add(Path.Combine(root, "Tests", "BitSprint.IntegrationTests", "DashboardOffline.cjs"));
        browser.ArgumentList.Add(client.BaseAddress!.ToString());
        browser.ArgumentList.Add(scenario);
        browser.Environment["BITSPRINT_DASHBOARD_FIXTURE_PASSWORD"] = Password;

        using var process = Process.Start(browser)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            if (controlled is not null && await process.StandardOutput.ReadLineAsync(timeout.Token) == "loading-visible")
            {
                await controlled.Started.Task.WaitAsync(timeout.Token);
                if (scenario != "cancel")
                {
                    controlled.Fail.TrySetResult();
                }

                await process.StandardInput.WriteLineAsync("read-started");
            }

            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            controlled?.Fail.TrySetResult();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        Assert.True(process.ExitCode == 0, await errors);
    }

    private sealed class ControlledDashboardFactory(Store store)
        : DbCommandInterceptor, IDbContextFactory<PostgresIdentityDbContext>
    {
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);
        public int QueryFailures { get; private set; }
        public ILoggerFactory? LoggerFactory { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PostgresIdentityDbContext CreateDbContext() => store.CreateDbContext();

        public Task<PostgresIdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            var db = Interlocked.Increment(ref attempts) == 1
                ? store.CreateDbContext([this], LoggerFactory)
                : store.CreateDbContext();
            return System.Threading.Tasks.Task.FromResult(db);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try
            {
                await Fail.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Canceled.TrySetResult();
                throw;
            }

            QueryFailures++;
            throw new Npgsql.NpgsqlException(StorageDiagnostic);
        }
    }

    private sealed class OfflineBrowserFactAttribute : FactAttribute
    {
        public OfflineBrowserFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE")))
            {
                Skip = "Set BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE to the local Playwright module to run Chromium.";
            }
        }
    }
}
