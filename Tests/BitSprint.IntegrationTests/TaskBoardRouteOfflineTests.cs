using System.Diagnostics;
using System.Net;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class TaskBoardRouteOfflineTests
{
    private const string OwnerA = "board-owner-a";
    private const string OwnerB = "board-owner-b";

    [OfflineBrowserFact]
    public async Task FailedStatusSelectionRestoresSavedValueAndCanBeRetried()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var project = (await workItems.CreateAsync(OwnerA, new("Browser Board", WorkItemType.Project, null, null))).Value!;
        var task = (await tasks.CreateAsync(OwnerA, project.Id, new("Retry this move"))).Value!;
        var attempts = 0;
        var factory = new WorkItemServiceOfflineTests.InterceptingDbContextFactory(store,
            [new FailFirstSave(() => Interlocked.Increment(ref attempts))]);
        await using var app = CreateAuthenticatedFactory(factory, clock);
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = app.CreateClient();
        var root = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var browser = new ProcessStartInfo("node") { RedirectStandardError = true };
        browser.ArgumentList.Add(Path.Combine(root, "Tests", "BitSprint.IntegrationTests", "TaskBoardStatusOffline.cjs"));
        browser.ArgumentList.Add(new Uri(client.BaseAddress!, $"/app/work-items/{project.Id}").ToString());
        browser.ArgumentList.Add(OwnerA);
        browser.ArgumentList.Add(task.Id.ToString());

        using var process = Process.Start(browser)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        Assert.True(process.ExitCode == 0, await errors);
        Assert.Equal(2, attempts);
        var persisted = Assert.Single((await tasks.GetBoardAsync(OwnerA, project.Id)).Value!.Tasks);
        Assert.Equal(WorkTaskStatus.Done, persisted.Status);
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

    private sealed class FailFirstSave(Func<int> countAttempt) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            countAttempt() == 1
                ? ValueTask.FromException<InterceptionResult<int>>(new DbUpdateException("Synthetic failed move"))
                : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task ProjectDetailRendersCreateTaskThreeColumnBoardFiltersAndEmptyProgressHint()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Empty Board Project", WorkItemType.Project, "Break this down", null))).Value!;

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var client = factory.CreateAuthenticatedClient(OwnerA, "student_a");

        using var response = await client.GetAsync($"/app/work-items/{project.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Create Task", html, StringComparison.Ordinal);
        Assert.Contains("0%", html, StringComparison.Ordinal);
        Assert.Contains("0 of 0 tasks completed", html, StringComparison.Ordinal);
        Assert.Contains("Not Started", html, StringComparison.Ordinal);
        Assert.Contains("No tasks yet", html, StringComparison.Ordinal);
        Assert.Contains("To Do", html, StringComparison.Ordinal);
        Assert.Contains("In Progress", html, StringComparison.Ordinal);
        Assert.Contains("Done", html, StringComparison.Ordinal);
        Assert.Contains("Status Filter", html, StringComparison.Ordinal);
        Assert.Contains("Priority Filter", html, StringComparison.Ordinal);
        Assert.Contains("Sort Tasks", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectDetailRendersSeededTasksProgressUrgencyAndIsolatesCrossAccountAccess()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero)); // 2026-12-07 10:00 Asia/Manila
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var projectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Alpha Capstone", WorkItemType.Project, null, null))).Value!;
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("Secret Done Task", WorkTaskStatus.Done, WorkTaskPriority.High, null, new DateOnly(2026, 12, 1)))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("Secret Overdue Task", WorkTaskStatus.ToDo, WorkTaskPriority.Low, null, new DateOnly(2026, 12, 6)))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("Secret Due Today Task", WorkTaskStatus.InProgress, WorkTaskPriority.Medium, null, new DateOnly(2026, 12, 7)))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("Secret Upcoming Task", WorkTaskStatus.ToDo, WorkTaskPriority.Medium, null, new DateOnly(2026, 12, 12)))).Succeeded);

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var clientA = factory.CreateAuthenticatedClient(OwnerA, "student_a");
        using var clientB = factory.CreateAuthenticatedClient(OwnerB, "student_b");

        using var responseA = await clientA.GetAsync($"/app/work-items/{projectA.Id}");
        var htmlA = await responseA.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);
        Assert.Contains("25%", htmlA, StringComparison.Ordinal);
        Assert.Contains("1 of 4 tasks completed", htmlA, StringComparison.Ordinal);
        Assert.Contains("Secret Done Task", htmlA, StringComparison.Ordinal);
        Assert.Contains("Secret Overdue Task", htmlA, StringComparison.Ordinal);
        Assert.Contains("Secret Due Today Task", htmlA, StringComparison.Ordinal);
        Assert.Contains("Secret Upcoming Task", htmlA, StringComparison.Ordinal);
        Assert.Contains("Completed", htmlA, StringComparison.Ordinal);
        Assert.Contains("Overdue", htmlA, StringComparison.Ordinal);
        Assert.Contains("Due Today", htmlA, StringComparison.Ordinal);
        Assert.Contains("Upcoming", htmlA, StringComparison.Ordinal);

        // Work items list shows lightweight task progress on Project card
        using var listResponseA = await clientA.GetAsync("/app/work-items");
        var listHtmlA = await listResponseA.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, listResponseA.StatusCode);
        Assert.Contains("1/4 tasks (25%)", listHtmlA, StringComparison.Ordinal);

        // Owner B requesting Owner A's Project gets HTTP 404 with zero task title leakage
        using var crossResponse = await clientB.GetAsync($"/app/work-items/{projectA.Id}");
        var crossHtml = await crossResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, crossResponse.StatusCode);
        Assert.DoesNotContain("Secret Done Task", crossHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret Overdue Task", crossHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha Capstone", crossHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssignmentDetailRendersStandaloneNoteWithZeroTaskBoardMarkup()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var assignment = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Database Quiz 3", WorkItemType.Assignment, "Submit PDF", new DateOnly(2026, 12, 10)))).Value!;

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var client = factory.CreateAuthenticatedClient(OwnerA, "student_a");

        using var response = await client.GetAsync($"/app/work-items/{assignment.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Database Quiz 3", html, StringComparison.Ordinal);
        Assert.Contains("standalone deliverable", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Create Task", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-task-board", html, StringComparison.Ordinal);

        // List page also omits task progress counts for Assignments
        using var listResponse = await client.GetAsync("/app/work-items");
        var listHtml = await listResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.Contains("Database Quiz 3", listHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("tasks (", listHtml, StringComparison.Ordinal);
    }

    private static WorkspaceRouteOfflineTests.WorkspaceOfflineFactory CreateAuthenticatedFactory(
        IDbContextFactory<PostgresIdentityDbContext> dbFactory,
        TimeProvider clock) =>
        new(services =>
        {
            services.RemoveAll<IDbContextFactory<PostgresIdentityDbContext>>();
            services.AddSingleton(dbFactory);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(clock);
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = WorkspaceRouteOfflineTests.TestHeaderAuthHandler.SchemeName;
                options.DefaultChallengeScheme = WorkspaceRouteOfflineTests.TestHeaderAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, WorkspaceRouteOfflineTests.TestHeaderAuthHandler>(
                WorkspaceRouteOfflineTests.TestHeaderAuthHandler.SchemeName, _ => { });
        });
}
