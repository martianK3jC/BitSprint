using System.Net;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class MilestoneRouteOfflineTests
{
    private const string OwnerA = "milestone-route-a";
    private const string OwnerB = "milestone-route-b";

    [Fact]
    public async Task ProjectDetailRendersMilestonePanelEmptyStateAndAddMilestone()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Empty Milestones Project", WorkItemType.Project, null, null))).Value!;

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var client = factory.CreateAuthenticatedClient(OwnerA, "student_a");

        using var response = await client.GetAsync($"/app/work-items/{project.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-testid=\"milestone-counts\"", html, StringComparison.Ordinal);
        Assert.Contains("0 of 0 milestones completed", html, StringComparison.Ordinal);
        Assert.Contains("Add Milestone", html, StringComparison.Ordinal);
        Assert.Contains("No milestones yet", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"milestone-row\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectDetailRendersSeededMilestonesInChronologicalOrderWithCountsAndManilaStates()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        // 2026-12-07 02:00:00 UTC == 2026-12-07 10:00:00 Asia/Manila
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Timeline Project", WorkItemType.Project, null, null))).Value!;

        // Create out of chronological order: upcoming (Dec 12), completed-past (Dec 2), overdue (Dec 6)
        Assert.True((await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Final Submission", new DateOnly(2026, 12, 12)))).Succeeded);
        clock.Advance(TimeSpan.FromMinutes(1));
        var completedPast = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Proposal Approved", new DateOnly(2026, 12, 2)))).Value!;
        Assert.True((await milestones.SetCompletionAsync(OwnerA, project.Id, completedPast.Id, true)).Succeeded);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Draft Review", new DateOnly(2026, 12, 6)))).Succeeded);

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var client = factory.CreateAuthenticatedClient(OwnerA, "student_a");

        using var response = await client.GetAsync($"/app/work-items/{project.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-testid=\"milestone-counts\"", html, StringComparison.Ordinal);
        Assert.Contains("1 of 3 milestones completed", html, StringComparison.Ordinal);

        // Chronological order: Dec 2 -> Dec 6 -> Dec 12
        var idxFirst = html.IndexOf("Proposal Approved", StringComparison.Ordinal);
        var idxSecond = html.IndexOf("Draft Review", StringComparison.Ordinal);
        var idxThird = html.IndexOf("Final Submission", StringComparison.Ordinal);
        Assert.True(idxFirst > 0 && idxSecond > idxFirst && idxThird > idxSecond,
            $"Expected chronological order in HTML, got indices {idxFirst}, {idxSecond}, {idxThird}.");

        Assert.Contains("2026-12-02", html, StringComparison.Ordinal);
        Assert.Contains("2026-12-06", html, StringComparison.Ordinal);
        Assert.Contains("2026-12-12", html, StringComparison.Ordinal);
        Assert.Contains("Mark Proposal Approved incomplete", html, StringComparison.Ordinal);
        Assert.Contains("Mark Draft Review complete", html, StringComparison.Ordinal);
        Assert.Contains("Mark Final Submission complete", html, StringComparison.Ordinal);

        // Verify per-row chips by slicing the milestone rows.
        var rowSplit = html.Split("data-testid=\"milestone-row\"");
        Assert.Equal(4, rowSplit.Length); // prefix + 3 rows
        Assert.Contains("Completed", rowSplit[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Overdue", rowSplit[1], StringComparison.Ordinal);
        Assert.Contains("Overdue", rowSplit[2], StringComparison.Ordinal);
        Assert.DoesNotContain("Completed", rowSplit[2], StringComparison.Ordinal);
        Assert.DoesNotContain("Overdue", rowSplit[3], StringComparison.Ordinal);
        Assert.DoesNotContain("Completed", rowSplit[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssignmentDetailRendersNoMilestoneMarkupAndUpdatedStandaloneNote()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var assignment = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Standalone Essay", WorkItemType.Assignment, "Write reflection", new DateOnly(2026, 12, 10)))).Value!;

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var client = factory.CreateAuthenticatedClient(OwnerA, "student_a");

        using var response = await client.GetAsync($"/app/work-items/{assignment.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Standalone Essay", html, StringComparison.Ordinal);
        Assert.Contains("without nested tasks or milestones", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Add Milestone", html, StringComparison.Ordinal);
        Assert.DoesNotContain("milestone-counts", html, StringComparison.Ordinal);
        Assert.DoesNotContain("milestone-row", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectDetailIsolatesCrossAccountMilestoneAccess()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var projectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Private Owner A Project", WorkItemType.Project, null, null))).Value!;
        Assert.True((await milestones.CreateAsync(OwnerA, projectA.Id, new MilestoneInput("Top Secret Milestone", new DateOnly(2026, 12, 11)))).Succeeded);

        await using var factory = CreateAuthenticatedFactory(store, clock);
        using var clientB = factory.CreateAuthenticatedClient(OwnerB, "student_b");

        using var response = await clientB.GetAsync($"/app/work-items/{projectA.Id}");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Private Owner A Project", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Top Secret Milestone", html, StringComparison.Ordinal);
        Assert.DoesNotContain("milestone-row", html, StringComparison.Ordinal);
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
