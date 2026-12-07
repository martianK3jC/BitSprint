using System.Collections.Concurrent;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class MilestonePostgresTests : IAsyncLifetime
{
    // 2026-12-07 15:59:59 UTC == 2026-12-07 23:59:59 Asia/Manila
    private readonly TestClock clock = new(new DateTimeOffset(2026, 12, 7, 15, 59, 59, TimeSpan.Zero));
    private readonly FixtureWrites writes = new();
    private readonly Dictionary<string, string> accounts = new(StringComparer.Ordinal);
    private FoundationTestHost host = null!;

    public async Task InitializeAsync() => host = await FoundationTestHost.CreateAsync(
        configureTestServices: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<PostgresIdentityDbContext>(options => options.AddInterceptors(writes));
        });

    public async Task DisposeAsync()
    {
        if (host is null)
        {
            return;
        }

        try
        {
            await using var db = await OpenContextAsync(host.Services);
            foreach (var (id, projectId) in writes.Milestones)
            {
                await db.Milestones.Where(milestone => milestone.Id == id && milestone.WorkItemId == projectId)
                    .ExecuteDeleteAsync();
            }

            foreach (var (id, projectId) in writes.Tasks)
            {
                await db.TaskItems.Where(task => task.Id == id && task.WorkItemId == projectId)
                    .ExecuteDeleteAsync();
            }

            foreach (var (id, ownerId) in writes.WorkItems)
            {
                await db.WorkItems.Where(item => item.Id == id && item.OwnerId == ownerId)
                    .ExecuteDeleteAsync();
            }

            await FoundationTestHost.CleanUpSignupsAsync(host.Services, accounts);

            var milestoneIds = writes.Milestones.Keys.ToArray();
            var taskIds = writes.Tasks.Keys.ToArray();
            var workItemIds = writes.WorkItems.Keys.ToArray();
            var accountIds = accounts.Keys.ToArray();
            Assert.False(await db.Milestones.AnyAsync(milestone => milestoneIds.Contains(milestone.Id)));
            Assert.False(await db.TaskItems.AnyAsync(task => taskIds.Contains(task.Id)));
            Assert.False(await db.WorkItems.AnyAsync(item => workItemIds.Contains(item.Id)));
            Assert.False(await db.Users.AnyAsync(user => accountIds.Contains(user.Id)));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProjectCrudOrderingCountsAndManilaBoundariesSurviveFreshHost()
    {
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var milestones = scope.ServiceProvider.GetRequiredService<MilestoneService>();

        var project = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        var assignment = await CreateWorkItemAsync(workItems, owner, WorkItemType.Assignment);
        var otherProject = await CreateWorkItemAsync(workItems, other, WorkItemType.Project);

        // Seed 4 tasks (1 Done => 25% In Progress) so we verify milestone transitions leave task progress unchanged.
        var doneTask = await tasks.CreateAsync(owner, project, new TaskItemInput("Task 1", WorkTaskStatus.Done));
        Assert.Equal(TaskItemOperationStatus.Success, doneTask.Status);
        for (var i = 2; i <= 4; i++)
        {
            Assert.Equal(
                TaskItemOperationStatus.Success,
                (await tasks.CreateAsync(owner, project, new TaskItemInput($"Task {i}"))).Status);
        }

        // Seed another owner's milestone to verify owner-scoped counts.
        Saved(await milestones.CreateAsync(other, otherProject, new MilestoneInput("Other owner milestone", new DateOnly(2026, 12, 9))));

        var expectedProgress = new ProjectTaskProgress(4, 1, 25, "In Progress");
        Assert.Equal(new MilestoneCounts(0, 0), Saved(await milestones.ListAsync(owner, project)).Counts);

        // Create milestones out of chronological order, including CreatedAtUtc tie and explicit Id tie.
        var targetToday = new DateOnly(2026, 12, 7);
        var late = Saved(await milestones.CreateAsync(owner, project, new MilestoneInput("  Final Demo  ", new DateOnly(2026, 12, 15))));
        Assert.Equal("Final Demo", late.Title);
        Assert.False(late.IsCompleted);
        Assert.Null(late.CompletedAtUtc);
        Assert.Equal(MilestoneState.Upcoming, late.State);

        var boundary = Saved(await milestones.CreateAsync(owner, project, new MilestoneInput("Manila Midnight Checkpoint", targetToday)));
        Assert.Equal(MilestoneState.Upcoming, boundary.State);
        Assert.Equal(string.Empty, boundary.StateLabel);

        // Advance 1 second across 00:00 Asia/Manila (16:00:00Z) so 2026-12-07 becomes Overdue.
        clock.Advance(TimeSpan.FromSeconds(1));
        var afterMidnight = Saved(await milestones.ListAsync(owner, project));
        var overdueBeforeComplete = afterMidnight.Milestones.Single(m => m.Id == boundary.Id);
        Assert.Equal(MilestoneState.Overdue, overdueBeforeComplete.State);
        Assert.Equal("Overdue", overdueBeforeComplete.StateLabel);

        // Same TargetDate (2026-12-10), distinct CreatedAtUtc.
        clock.Advance(TimeSpan.FromSeconds(1));
        var dec10First = Saved(await milestones.CreateAsync(owner, project, new MilestoneInput("Dec 10 First", new DateOnly(2026, 12, 10))));
        clock.Advance(TimeSpan.FromSeconds(1));
        var dec10Second = Saved(await milestones.CreateAsync(owner, project, new MilestoneInput("Dec 10 Second", new DateOnly(2026, 12, 10))));

        // Exact TargetDate + CreatedAtUtc tie with deterministic GUIDs inserted in reverse order.
        var sameCreatedAt = clock.GetUtcNow().AddSeconds(1);
        var lowId = Guid.Parse("00000000-0000-7000-8000-000000000011");
        var highId = Guid.Parse("00000000-0000-7000-8000-000000000012");
        await using (var seedDb = await OpenContextAsync(host.Services))
        {
            seedDb.Milestones.AddRange(
                new Milestone
                {
                    Id = highId,
                    WorkItemId = project,
                    Title = "Tie High Id",
                    TargetDate = new DateOnly(2026, 12, 12),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = sameCreatedAt,
                },
                new Milestone
                {
                    Id = lowId,
                    WorkItemId = project,
                    Title = "Tie Low Id",
                    TargetDate = new DateOnly(2026, 12, 12),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = sameCreatedAt,
                });
            await seedDb.SaveChangesAsync();
        }

        // Edit Title and TargetDate (keeping past date) without altering completion state.
        var edited = Saved(await milestones.UpdateAsync(
            owner,
            project,
            boundary.Id,
            new MilestoneInput("  Manila Midnight Edited  ", targetToday)));
        Assert.Equal("Manila Midnight Edited", edited.Title);
        Assert.Equal(targetToday, edited.TargetDate);
        Assert.False(edited.IsCompleted);
        Assert.Null(edited.CompletedAtUtc);
        Assert.Equal(MilestoneState.Overdue, edited.State);

        // Complete past-due milestone: sets CompletedAtUtc, transitions Overdue -> Completed, keeps task progress 25%.
        clock.Advance(TimeSpan.FromSeconds(5));
        var completedAt = clock.GetUtcNow();
        var completed = Saved(await milestones.SetCompletionAsync(owner, project, boundary.Id, true));
        Assert.True(completed.IsCompleted);
        Assert.Equal(completedAt, completed.CompletedAtUtc);
        Assert.Equal(TimeSpan.Zero, completed.CompletedAtUtc!.Value.Offset);
        Assert.Equal(MilestoneState.Completed, completed.State);
        Assert.Equal("Completed", completed.StateLabel);

        // Same-state toggle preserves original CompletedAtUtc.
        clock.Advance(TimeSpan.FromSeconds(10));
        var sameState = Saved(await milestones.SetCompletionAsync(owner, project, boundary.Id, true));
        Assert.Equal(completedAt, sameState.CompletedAtUtc);

        // Simulate an application restart with a fresh FoundationTestHost & NpgsqlDataSource.
        await using var restarted = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        using var restartedScope = restarted.Services.CreateScope();
        var restartedWorkItems = restartedScope.ServiceProvider.GetRequiredService<WorkItemService>();
        var restartedMilestones = restartedScope.ServiceProvider.GetRequiredService<MilestoneService>();

        var persistedSnapshot = Saved(await restartedMilestones.ListAsync(owner, project));
        Assert.Equal(new MilestoneCounts(6, 1), persistedSnapshot.Counts);
        Assert.Equal(
            [boundary.Id, dec10First.Id, dec10Second.Id, lowId, highId, late.Id],
            persistedSnapshot.Milestones.Select(m => m.Id).ToArray());

        var persistedBoundary = persistedSnapshot.Milestones[0];
        Assert.Equal(completed, persistedBoundary);
        Assert.Equal(targetToday, persistedBoundary.TargetDate);
        Assert.Equal(completedAt, persistedBoundary.CompletedAtUtc);
        Assert.Equal(TimeSpan.Zero, persistedBoundary.CompletedAtUtc!.Value.Offset);
        Assert.Equal(MilestoneState.Completed, persistedBoundary.State);

        // WorkItemService.ListAsync populates MilestoneCounts for owned Projects only and leaves TaskProgress at 25%.
        var listedWorkItems = await restartedWorkItems.ListAsync(owner);
        Assert.Equal(WorkItemOperationStatus.Success, listedWorkItems.Status);
        var projectCard = listedWorkItems.Value!.Single(w => w.Id == project);
        var assignmentCard = listedWorkItems.Value!.Single(w => w.Id == assignment);
        Assert.Equal(new MilestoneCounts(6, 1), projectCard.MilestoneCounts);
        Assert.Equal(expectedProgress, projectCard.TaskProgress);
        Assert.Null(assignmentCard.MilestoneCounts);
        Assert.Null(assignmentCard.TaskProgress);

        // Reopen clears CompletedAtUtc, restores Overdue on past TargetDate, updates counts, leaves TaskProgress at 25%.
        var reopened = Saved(await restartedMilestones.SetCompletionAsync(owner, project, boundary.Id, false));
        Assert.False(reopened.IsCompleted);
        Assert.Null(reopened.CompletedAtUtc);
        Assert.Equal(MilestoneState.Overdue, reopened.State);

        var afterReopenCards = await restartedWorkItems.ListAsync(owner);
        var reopenedProjectCard = afterReopenCards.Value!.Single(w => w.Id == project);
        Assert.Equal(new MilestoneCounts(6, 0), reopenedProjectCard.MilestoneCounts);
        Assert.Equal(expectedProgress, reopenedProjectCard.TaskProgress);

        // Delete removes only the targeted milestone.
        Assert.True(Saved(await restartedMilestones.DeleteAsync(owner, project, boundary.Id)));
        var afterDelete = Saved(await restartedMilestones.ListAsync(owner, project));
        Assert.Equal(new MilestoneCounts(5, 0), afterDelete.Counts);
        Assert.DoesNotContain(afterDelete.Milestones, m => m.Id == boundary.Id);
    }

    [Fact]
    public async Task IsolationAssignmentExclusionConversionBlockAndDualChildCascadeWork()
    {
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var milestones = scope.ServiceProvider.GetRequiredService<MilestoneService>();

        var targetProject = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        var keepProject = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        var conversionProject = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        var assignment = await CreateWorkItemAsync(workItems, owner, WorkItemType.Assignment);
        var otherProject = await CreateWorkItemAsync(workItems, other, WorkItemType.Project);

        var targetTask = await tasks.CreateAsync(owner, targetProject, new TaskItemInput("Target Task"));
        Assert.Equal(TaskItemOperationStatus.Success, targetTask.Status);
        var keepTask = await tasks.CreateAsync(owner, keepProject, new TaskItemInput("Keep Task"));
        Assert.Equal(TaskItemOperationStatus.Success, keepTask.Status);
        var otherTask = await tasks.CreateAsync(other, otherProject, new TaskItemInput("Other Task"));
        Assert.Equal(TaskItemOperationStatus.Success, otherTask.Status);

        var targetMilestone = Saved(await milestones.CreateAsync(owner, targetProject, new MilestoneInput("Target Milestone", new DateOnly(2026, 12, 10))));
        var keepMilestone = Saved(await milestones.CreateAsync(owner, keepProject, new MilestoneInput("Keep Milestone", new DateOnly(2026, 12, 11))));
        var conversionMilestone = Saved(await milestones.CreateAsync(owner, conversionProject, new MilestoneInput("Blocks Conversion", new DateOnly(2026, 12, 12))));
        var otherMilestone = Saved(await milestones.CreateAsync(other, otherProject, new MilestoneInput("Other Milestone", new DateOnly(2026, 12, 13))));

        // Neutral NotFound for missing, Assignment, cross-account, and mismatched parent-child requests.
        var missing = await milestones.ListAsync(owner, Guid.NewGuid());
        Assert.Equal(MilestoneOperationStatus.NotFound, missing.Status);
        Assert.Null(missing.Value);
        Assert.Equal(missing, await milestones.ListAsync(owner, assignment));
        Assert.Equal(missing, await milestones.ListAsync(other, targetProject));

        var deniedInput = new MilestoneInput("Denied Write", new DateOnly(2026, 12, 15));
        AssertMissing(await milestones.CreateAsync(other, targetProject, deniedInput), missing.ErrorMessage);
        AssertMissing(await milestones.CreateAsync(owner, assignment, deniedInput), missing.ErrorMessage);

        foreach (var (account, parent) in new[]
        {
            (other, targetProject),
            (other, otherProject),
            (owner, keepProject),
            (owner, assignment),
        })
        {
            AssertMissing(await milestones.UpdateAsync(account, parent, targetMilestone.Id, deniedInput), missing.ErrorMessage);
            AssertMissing(await milestones.SetCompletionAsync(account, parent, targetMilestone.Id, true), missing.ErrorMessage);
            AssertMissing(await milestones.DeleteAsync(account, parent, targetMilestone.Id), missing.ErrorMessage);
        }

        Assert.Equal(targetMilestone, Assert.Single(Saved(await milestones.ListAsync(owner, targetProject)).Milestones));

        // Project with milestones (and no tasks) cannot convert to Assignment until milestone is deleted.
        var blockedConversion = await workItems.UpdateAsync(
            owner,
            conversionProject,
            new WorkItemInput("Try Assignment", WorkItemType.Assignment, null, null));
        Assert.Equal(WorkItemOperationStatus.ValidationFailed, blockedConversion.Status);
        Assert.Equal(
            "Remove this Project's tasks and milestones before changing it to an Assignment.",
            blockedConversion.ValidationErrors![nameof(WorkItem.Type)]);
        Assert.Equal(WorkItemType.Project, (await workItems.GetByIdAsync(owner, conversionProject)).Value!.Type);

        Assert.True(Saved(await milestones.DeleteAsync(owner, conversionProject, conversionMilestone.Id)));
        var allowedConversion = await workItems.UpdateAsync(
            owner,
            conversionProject,
            new WorkItemInput("Now Assignment", WorkItemType.Assignment, null, null));
        Assert.Equal(WorkItemOperationStatus.Success, allowedConversion.Status);
        AssertMissing(await milestones.CreateAsync(owner, conversionProject, deniedInput), missing.ErrorMessage);

        // Deleting a Project cascades both TaskItems and Milestones while keeping sibling and other-account rows intact.
        await using var db = await OpenContextAsync(host.Services);
        Assert.False(await db.Milestones.AnyAsync(row => row.WorkItemId == assignment));
        Assert.Equal(WorkItemOperationStatus.Success, (await workItems.DeleteAsync(owner, targetProject)).Status);

        Assert.False(await db.WorkItems.AnyAsync(row => row.Id == targetProject));
        Assert.False(await db.TaskItems.AnyAsync(row => row.Id == targetTask.Value!.Id));
        Assert.False(await db.Milestones.AnyAsync(row => row.Id == targetMilestone.Id));

        Assert.True(await db.TaskItems.AnyAsync(row => row.Id == keepTask.Value!.Id));
        Assert.Equal(keepMilestone, Assert.Single(Saved(await milestones.ListAsync(owner, keepProject)).Milestones));
        Assert.True(await db.TaskItems.AnyAsync(row => row.Id == otherTask.Value!.Id));
        Assert.Equal(otherMilestone, Assert.Single(Saved(await milestones.ListAsync(other, otherProject)).Milestones));
    }

    [Fact]
    public async Task PostgresCheckConstraintsAndOutageHandlingLeaveSavedMilestoneIntact()
    {
        var owner = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var milestones = scope.ServiceProvider.GetRequiredService<MilestoneService>();

        var project = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        var saved = Saved(await milestones.CreateAsync(owner, project, new MilestoneInput("Survives Outage", new DateOnly(2026, 12, 14))));

        var now = clock.GetUtcNow();
        var probes = new (Milestone Row, string SqlState, string Constraint)[]
        {
            (
                new Milestone
                {
                    Id = Guid.CreateVersion7(),
                    WorkItemId = project,
                    Title = "   ",
                    TargetDate = new DateOnly(2026, 12, 14),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = now,
                },
                PostgresErrorCodes.CheckViolation,
                "CK_Milestones_Title_NotBlank"
            ),
            (
                new Milestone
                {
                    Id = Guid.CreateVersion7(),
                    WorkItemId = project,
                    Title = "Completed without timestamp",
                    TargetDate = new DateOnly(2026, 12, 14),
                    IsCompleted = true,
                    CompletedAtUtc = null,
                    CreatedAtUtc = now,
                },
                PostgresErrorCodes.CheckViolation,
                "CK_Milestones_Completion_Consistent"
            ),
            (
                new Milestone
                {
                    Id = Guid.CreateVersion7(),
                    WorkItemId = project,
                    Title = "Incomplete with timestamp",
                    TargetDate = new DateOnly(2026, 12, 14),
                    IsCompleted = false,
                    CompletedAtUtc = now,
                    CreatedAtUtc = now,
                },
                PostgresErrorCodes.CheckViolation,
                "CK_Milestones_Completion_Consistent"
            ),
            (
                new Milestone
                {
                    Id = Guid.CreateVersion7(),
                    WorkItemId = Guid.NewGuid(),
                    Title = "Orphan parent",
                    TargetDate = new DateOnly(2026, 12, 14),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = now,
                },
                PostgresErrorCodes.ForeignKeyViolation,
                "FK_Milestones_WorkItems_WorkItemId"
            ),
        };

        foreach (var (row, sqlState, constraint) in probes)
        {
            await using var db = await OpenContextAsync(host.Services);
            db.Milestones.Add(row);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(sqlState, postgres.SqlState);
            Assert.Equal(constraint, postgres.ConstraintName);
        }

        await host.WithStorageUnavailableAsync(async (_, services) =>
        {
            using var outageScope = services.CreateScope();
            var outage = outageScope.ServiceProvider.GetRequiredService<MilestoneService>();
            AssertUnavailable(await outage.ListAsync(owner, project));
            AssertUnavailable(await outage.CreateAsync(owner, project, new MilestoneInput("Never inserted", new DateOnly(2026, 12, 15))));
            AssertUnavailable(await outage.UpdateAsync(owner, project, saved.Id, new MilestoneInput("Never updated", new DateOnly(2026, 12, 16))));
            AssertUnavailable(await outage.SetCompletionAsync(owner, project, saved.Id, true));
            AssertUnavailable(await outage.DeleteAsync(owner, project, saved.Id));
        });

        Assert.Equal(saved, Assert.Single(Saved(await milestones.ListAsync(owner, project)).Milestones));
    }

    [Fact]
    public async Task MilestoneCreationCannotCommitAfterConcurrentProjectConversion()
    {
        var owner = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var milestones = scope.ServiceProvider.GetRequiredService<MilestoneService>();
        var project = await CreateWorkItemAsync(workItems, owner, WorkItemType.Project);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        WorkItemOperationStatus? conversion = null;

        // Milestone creation has read the Project inside Serializable, before its INSERT reaches PostgreSQL.
        writes.BeforeMilestoneInsert = async () =>
        {
            var converted = await workItems.UpdateAsync(
                owner,
                project,
                new WorkItemInput("Converted", WorkItemType.Assignment, null, null),
                timeout.Token);
            conversion = converted.Status;
        };

        var creation = await milestones.CreateAsync(
            owner,
            project,
            new MilestoneInput("Racing milestone", new DateOnly(2026, 12, 15)),
            timeout.Token);

        Assert.Equal(WorkItemOperationStatus.Success, conversion);
        Assert.Equal(MilestoneOperationStatus.StorageUnavailable, creation.Status);
        Assert.Equal(MilestoneOperationStatus.NotFound, (await milestones.ListAsync(owner, project)).Status);

        await using var db = await OpenContextAsync(host.Services);
        var item = await db.WorkItems.SingleAsync(row => row.Id == project && row.OwnerId == owner);
        Assert.Equal(WorkItemType.Assignment, item.Type);
        Assert.False(await db.Milestones.AnyAsync(row => row.WorkItemId == project));
    }

    private async Task<string> CreateOwnerAsync()
    {
        var fixture = host.NewAccount();
        host.TrackSignup(fixture);
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = fixture.Alias, Email = fixture.Email, EmailConfirmed = true };
        accounts.Add(user.Id, fixture.Alias.ToUpperInvariant());
        Assert.True((await users.CreateAsync(user)).Succeeded, "Could not create the synthetic Identity fixture.");
        return user.Id;
    }

    private static async Task<Guid> CreateWorkItemAsync(
        WorkItemService service,
        string owner,
        WorkItemType type = WorkItemType.Project)
    {
        var result = await service.CreateAsync(owner, new WorkItemInput("Milestone test parent", type, null, null));
        Assert.Equal(WorkItemOperationStatus.Success, result.Status);
        return result.Value!.Id;
    }

    private static Task<PostgresIdentityDbContext> OpenContextAsync(IServiceProvider services) =>
        services.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>().CreateDbContextAsync();

    private static T Saved<T>(MilestoneOperationResult<T> result)
    {
        Assert.Equal(MilestoneOperationStatus.Success, result.Status);
        return result.Value!;
    }

    private static void AssertMissing<T>(MilestoneOperationResult<T> result, string? expectedMessage)
    {
        Assert.Equal(MilestoneOperationStatus.NotFound, result.Status);
        Assert.Equal(expectedMessage, result.ErrorMessage);
        Assert.Equal(default, result.Value);
    }

    private static void AssertUnavailable<T>(MilestoneOperationResult<T> result)
    {
        Assert.Equal(MilestoneOperationStatus.StorageUnavailable, result.Status);
        Assert.Equal(MilestoneOperationResult<T>.Unavailable().ErrorMessage, result.ErrorMessage);
        Assert.DoesNotContain("storage-unavailable.invalid", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("offline", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(default, result.Value);
    }

    private sealed class FixtureWrites : SaveChangesInterceptor
    {
        public ConcurrentDictionary<Guid, Guid> Milestones { get; } = new();
        public ConcurrentDictionary<Guid, Guid> Tasks { get; } = new();
        public ConcurrentDictionary<Guid, string> WorkItems { get; } = new();
        public Func<Task>? BeforeMilestoneInsert { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            foreach (var entry in tracker.Entries<WorkItem>().Where(entry => entry.State == EntityState.Added))
            {
                WorkItems.TryAdd(entry.Entity.Id, entry.Entity.OwnerId);
            }

            foreach (var entry in tracker.Entries<TaskItem>().Where(entry => entry.State == EntityState.Added))
            {
                Tasks.TryAdd(entry.Entity.Id, entry.Entity.WorkItemId);
            }

            foreach (var entry in tracker.Entries<Milestone>().Where(entry => entry.State == EntityState.Added))
            {
                Milestones.TryAdd(entry.Entity.Id, entry.Entity.WorkItemId);
                if (BeforeMilestoneInsert is { } beforeInsert)
                {
                    BeforeMilestoneInsert = null;
                    await beforeInsert();
                }
            }

            return result;
        }
    }
}
