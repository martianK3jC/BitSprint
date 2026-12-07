using BitSprint.Models;
using BitSprint.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class MilestoneServiceOfflineTests
{
    private const string OwnerA = "milestone-owner-a";
    private const string OwnerB = "milestone-owner-b";

    [Fact]
    public async Task ProjectMilestoneCrudOrdersChronologicallyAndTracksCompletedAtUtc()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        // 2026-12-07 02:00:00 UTC == 2026-12-07 10:00:00 Asia/Manila
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Capstone Project", WorkItemType.Project, null, null))).Value!;

        // Empty list
        var empty = await milestones.ListAsync(OwnerA, project.Id);
        Assert.True(empty.Succeeded);
        Assert.Equal(new MilestoneCounts(0, 0), empty.Value!.Counts);
        Assert.Empty(empty.Value.Milestones);

        // Create milestones out of chronological order, including CreatedAtUtc and Id tie-breakers.
        var late = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("  Final Demo  ", new DateOnly(2026, 12, 15)))).Value!;
        Assert.Equal("Final Demo", late.Title);
        Assert.False(late.IsCompleted);
        Assert.Null(late.CompletedAtUtc);
        Assert.Equal(MilestoneState.Upcoming, late.State);

        clock.Advance(TimeSpan.FromMinutes(1));
        var overdue = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Proposal Draft", new DateOnly(2026, 12, 5)))).Value!;
        Assert.Equal(MilestoneState.Overdue, overdue.State);
        Assert.Equal("Overdue", overdue.StateLabel);

        // Same TargetDate (2026-12-10), distinct CreatedAtUtc
        clock.Advance(TimeSpan.FromMinutes(1));
        var dec10First = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Dec 10 Early", new DateOnly(2026, 12, 10)))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var dec10Second = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Dec 10 Later", new DateOnly(2026, 12, 10)))).Value!;

        // Seed exact TargetDate + CreatedAtUtc tie with explicit Guids to prove Id ASC tie-breaker.
        var sameUtc = clock.GetUtcNow().AddMinutes(1);
        var lowerId = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var higherId = Guid.Parse("00000000-0000-7000-8000-000000000002");
        await using (var seedDb = await store.CreateDbContextAsync())
        {
            seedDb.Milestones.AddRange(
                new Milestone
                {
                    Id = higherId,
                    WorkItemId = project.Id,
                    Title = "Tie High Id",
                    TargetDate = new DateOnly(2026, 12, 12),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = sameUtc,
                },
                new Milestone
                {
                    Id = lowerId,
                    WorkItemId = project.Id,
                    Title = "Tie Low Id",
                    TargetDate = new DateOnly(2026, 12, 12),
                    IsCompleted = false,
                    CompletedAtUtc = null,
                    CreatedAtUtc = sameUtc,
                });
            await seedDb.SaveChangesAsync();
        }

        var listed = await milestones.ListAsync(OwnerA, project.Id);
        Assert.True(listed.Succeeded);
        Assert.Equal(new MilestoneCounts(6, 0), listed.Value!.Counts);
        Assert.Equal(
            [overdue.Id, dec10First.Id, dec10Second.Id, lowerId, higherId, late.Id],
            listed.Value.Milestones.Select(m => m.Id).ToArray());

        // Edit Title and TargetDate only (does not alter IsCompleted/CompletedAtUtc)
        var edited = await milestones.UpdateAsync(
            OwnerA,
            project.Id,
            overdue.Id,
            new MilestoneInput("  Proposal Approved  ", new DateOnly(2026, 12, 4)));
        Assert.True(edited.Succeeded);
        Assert.Equal("Proposal Approved", edited.Value!.Title);
        Assert.Equal(new DateOnly(2026, 12, 4), edited.Value.TargetDate);
        Assert.False(edited.Value.IsCompleted);
        Assert.Null(edited.Value.CompletedAtUtc);
        Assert.Equal(MilestoneState.Overdue, edited.Value.State);

        // Complete sets CompletedAtUtc and transitions past milestone from Overdue to Completed
        clock.Advance(TimeSpan.FromMinutes(5));
        var completedAt = clock.GetUtcNow();
        var completed = await milestones.SetCompletionAsync(OwnerA, project.Id, overdue.Id, true);
        Assert.True(completed.Succeeded);
        Assert.True(completed.Value!.IsCompleted);
        Assert.Equal(completedAt, completed.Value.CompletedAtUtc);
        Assert.Equal(MilestoneState.Completed, completed.Value.State);
        Assert.Equal("Completed", completed.Value.StateLabel);

        // Same-state toggle is a no-op that preserves original CompletedAtUtc
        clock.Advance(TimeSpan.FromMinutes(10));
        var sameState = await milestones.SetCompletionAsync(OwnerA, project.Id, overdue.Id, true);
        Assert.True(sameState.Succeeded);
        Assert.Equal(completedAt, sameState.Value!.CompletedAtUtc);

        // Order stays in place after toggle; counts increase to 1 of 6
        var afterComplete = await milestones.ListAsync(OwnerA, project.Id);
        Assert.Equal(new MilestoneCounts(6, 1), afterComplete.Value!.Counts);
        Assert.Equal(
            [overdue.Id, dec10First.Id, dec10Second.Id, lowerId, higherId, late.Id],
            afterComplete.Value.Milestones.Select(m => m.Id).ToArray());

        // Reopen clears CompletedAtUtc and restores Overdue on past target date
        var reopened = await milestones.SetCompletionAsync(OwnerA, project.Id, overdue.Id, false);
        Assert.True(reopened.Succeeded);
        Assert.False(reopened.Value!.IsCompleted);
        Assert.Null(reopened.Value.CompletedAtUtc);
        Assert.Equal(MilestoneState.Overdue, reopened.Value.State);

        var afterReopen = await milestones.ListAsync(OwnerA, project.Id);
        Assert.Equal(new MilestoneCounts(6, 0), afterReopen.Value!.Counts);

        // Delete removes only the targeted milestone
        var deleted = await milestones.DeleteAsync(OwnerA, project.Id, overdue.Id);
        Assert.True(deleted.Succeeded);
        Assert.True(deleted.Value);

        var afterDelete = await milestones.ListAsync(OwnerA, project.Id);
        Assert.Equal(new MilestoneCounts(5, 0), afterDelete.Value!.Counts);
        Assert.DoesNotContain(afterDelete.Value.Milestones, m => m.Id == overdue.Id);
    }

    [Fact]
    public async Task InvalidInputIsRejectedWithoutWriting()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Validation Project", WorkItemType.Project, null, null))).Value!;
        var existing = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Valid Milestone", new DateOnly(2026, 12, 10)))).Value!;

        var blankCreate = await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("   ", new DateOnly(2026, 12, 10)));
        Assert.Equal(MilestoneOperationStatus.ValidationFailed, blankCreate.Status);
        Assert.Contains(nameof(Milestone.Title), blankCreate.ValidationErrors!.Keys);

        var missingDateCreate = await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("No Date", null));
        Assert.Equal(MilestoneOperationStatus.ValidationFailed, missingDateCreate.Status);
        Assert.Contains(nameof(Milestone.TargetDate), missingDateCreate.ValidationErrors!.Keys);

        var oversizedUpdate = await milestones.UpdateAsync(OwnerA, project.Id, existing.Id, new MilestoneInput(new string('Z', 101), new DateOnly(2026, 12, 12)));
        Assert.Equal(MilestoneOperationStatus.ValidationFailed, oversizedUpdate.Status);
        Assert.Contains(nameof(Milestone.Title), oversizedUpdate.ValidationErrors!.Keys);

        var list = await milestones.ListAsync(OwnerA, project.Id);
        var single = Assert.Single(list.Value!.Milestones);
        Assert.Equal("Valid Milestone", single.Title);
        Assert.Equal(new DateOnly(2026, 12, 10), single.TargetDate);
    }

    [Fact]
    public async Task AssignmentParentReturnsNeutralNotFoundForEveryOperation()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var assignment = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Standalone Lab", WorkItemType.Assignment, null, null))).Value!;
        var missingId = Guid.NewGuid();
        var missingParent = await milestones.ListAsync(OwnerA, missingId);

        var listResult = await milestones.ListAsync(OwnerA, assignment.Id);
        var createResult = await milestones.CreateAsync(OwnerA, assignment.Id, new MilestoneInput("Blocked", new DateOnly(2026, 12, 10)));
        var updateResult = await milestones.UpdateAsync(OwnerA, assignment.Id, Guid.NewGuid(), new MilestoneInput("Blocked", new DateOnly(2026, 12, 10)));
        var toggleResult = await milestones.SetCompletionAsync(OwnerA, assignment.Id, Guid.NewGuid(), true);
        var deleteResult = await milestones.DeleteAsync(OwnerA, assignment.Id, Guid.NewGuid());

        Assert.Equal(MilestoneOperationStatus.NotFound, listResult.Status);
        Assert.Equal(missingParent.ErrorMessage, listResult.ErrorMessage);
        Assert.Null(listResult.Value);

        Assert.Equal(MilestoneOperationStatus.NotFound, createResult.Status);
        Assert.Equal(missingParent.ErrorMessage, createResult.ErrorMessage);
        Assert.Equal(MilestoneOperationStatus.NotFound, updateResult.Status);
        Assert.Equal(missingParent.ErrorMessage, updateResult.ErrorMessage);
        Assert.Equal(MilestoneOperationStatus.NotFound, toggleResult.Status);
        Assert.Equal(missingParent.ErrorMessage, toggleResult.ErrorMessage);
        Assert.Equal(MilestoneOperationStatus.NotFound, deleteResult.Status);
        Assert.Equal(missingParent.ErrorMessage, deleteResult.ErrorMessage);

        await using var db = await store.CreateDbContextAsync();
        Assert.Equal(0, await db.Milestones.CountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOwnerIdReturnsUnauthorizedWithoutTouchingStore(string? ownerId)
    {
        var faultingFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
            new InvalidOperationException("Store should not be queried."));
        var service = new MilestoneService(faultingFactory, new TestClock(), NullLogger<MilestoneService>.Instance);

        Assert.Equal(MilestoneOperationStatus.Unauthorized, (await service.ListAsync(ownerId, Guid.NewGuid())).Status);
        Assert.Equal(MilestoneOperationStatus.Unauthorized, (await service.CreateAsync(ownerId, Guid.NewGuid(), new MilestoneInput("M", new DateOnly(2026, 12, 10)))).Status);
        Assert.Equal(MilestoneOperationStatus.Unauthorized, (await service.UpdateAsync(ownerId, Guid.NewGuid(), Guid.NewGuid(), new MilestoneInput("M", new DateOnly(2026, 12, 10)))).Status);
        Assert.Equal(MilestoneOperationStatus.Unauthorized, (await service.SetCompletionAsync(ownerId, Guid.NewGuid(), Guid.NewGuid(), true)).Status);
        Assert.Equal(MilestoneOperationStatus.Unauthorized, (await service.DeleteAsync(ownerId, Guid.NewGuid(), Guid.NewGuid())).Status);
    }

    [Fact]
    public async Task ConcurrentToggleMapsToNotFoundAndStorageOutageMapsToSanitizedStorageUnavailable()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var seedMilestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Resilient Project", WorkItemType.Project, null, null))).Value!;
        var created = (await seedMilestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Keep Me", new DateOnly(2026, 12, 10)))).Value!;

        // Real overlapping toggle: competitor completes the milestone before the outer call saves.
        var competitor = new BeforeFirstSave(async () =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            var won = await seedMilestones.SetCompletionAsync(OwnerA, project.Id, created.Id, true);
            Assert.True(won.Succeeded);
        });
        var racingFactory = new WorkItemServiceOfflineTests.InterceptingDbContextFactory(store, [competitor]);
        var racingService = new MilestoneService(racingFactory, clock, NullLogger<MilestoneService>.Instance);

        var raceResult = await racingService.SetCompletionAsync(OwnerA, project.Id, created.Id, true);
        Assert.Equal(MilestoneOperationStatus.NotFound, raceResult.Status);

        // Explicit concurrency exception on Update/Delete maps to NotFound.
        var concurrencyFactory = new WorkItemServiceOfflineTests.InterceptingDbContextFactory(
            store,
            [new WorkItemServiceOfflineTests.ThrowOnSaveInterceptor(() => new DbUpdateConcurrencyException("Concurrent change"))]);
        var concurrencyService = new MilestoneService(concurrencyFactory, clock, NullLogger<MilestoneService>.Instance);

        Assert.Equal(MilestoneOperationStatus.NotFound, (await concurrencyService.UpdateAsync(OwnerA, project.Id, created.Id, new MilestoneInput("Changed", new DateOnly(2026, 12, 11)))).Status);
        Assert.Equal(MilestoneOperationStatus.NotFound, (await concurrencyService.DeleteAsync(OwnerA, project.Id, created.Id)).Status);

        // Storage outage maps to sanitized StorageUnavailable across every operation.
        var outageFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
            new NpgsqlException("Host=secret-db.internal;Password=super-secret-value"));
        var outageService = new MilestoneService(outageFactory, clock, NullLogger<MilestoneService>.Instance);

        foreach (var (status, error) in new[]
        {
            ((await outageService.ListAsync(OwnerA, project.Id)).Status, (await outageService.ListAsync(OwnerA, project.Id)).ErrorMessage),
            ((await outageService.CreateAsync(OwnerA, project.Id, new MilestoneInput("M", new DateOnly(2026, 12, 10)))).Status, (await outageService.CreateAsync(OwnerA, project.Id, new MilestoneInput("M", new DateOnly(2026, 12, 10)))).ErrorMessage),
            ((await outageService.UpdateAsync(OwnerA, project.Id, created.Id, new MilestoneInput("M", new DateOnly(2026, 12, 10)))).Status, (await outageService.UpdateAsync(OwnerA, project.Id, created.Id, new MilestoneInput("M", new DateOnly(2026, 12, 10)))).ErrorMessage),
            ((await outageService.SetCompletionAsync(OwnerA, project.Id, created.Id, false)).Status, (await outageService.SetCompletionAsync(OwnerA, project.Id, created.Id, false)).ErrorMessage),
            ((await outageService.DeleteAsync(OwnerA, project.Id, created.Id)).Status, (await outageService.DeleteAsync(OwnerA, project.Id, created.Id)).ErrorMessage),
        })
        {
            Assert.Equal(MilestoneOperationStatus.StorageUnavailable, status);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.DoesNotContain("secret-db", error!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("super-secret", error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ProjectWithMilestonesCannotBecomeAnAssignment()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Milestone Project", WorkItemType.Project, null, null))).Value!;
        var milestone = (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Checkpoint 1", new DateOnly(2026, 12, 10)))).Value!;

        var conversion = await workItems.UpdateAsync(OwnerA, project.Id, new WorkItemInput("Rename", WorkItemType.Assignment, null, null));
        Assert.Equal(WorkItemOperationStatus.ValidationFailed, conversion.Status);
        Assert.Contains(nameof(WorkItem.Type), conversion.ValidationErrors!.Keys);
        Assert.Equal(
            "Remove this Project's tasks and milestones before changing it to an Assignment.",
            conversion.ValidationErrors[nameof(WorkItem.Type)]);

        var persisted = (await workItems.GetByIdAsync(OwnerA, project.Id)).Value!;
        Assert.Equal(WorkItemType.Project, persisted.Type);
        Assert.Equal(project.Title, persisted.Title);
        Assert.Equal(milestone.Id, Assert.Single((await milestones.ListAsync(OwnerA, project.Id)).Value!.Milestones).Id);

        Assert.True((await milestones.DeleteAsync(OwnerA, project.Id, milestone.Id)).Succeeded);
        Assert.True((await workItems.UpdateAsync(OwnerA, project.Id, new WorkItemInput("Rename", WorkItemType.Assignment, null, null))).Succeeded);
        Assert.Equal(
            MilestoneOperationStatus.NotFound,
            (await milestones.CreateAsync(OwnerA, project.Id, new MilestoneInput("Cannot add", new DateOnly(2026, 12, 11)))).Status);
    }

    [Fact]
    public async Task CrossAccountAndMismatchedParentReturnIdenticalNeutralNotFound()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var projectA1 = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Alpha Project", WorkItemType.Project, null, null))).Value!;
        var projectA2 = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Beta Project", WorkItemType.Project, null, null))).Value!;
        var projectB = (await workItems.CreateAsync(OwnerB, new WorkItemInput("Owner B Project", WorkItemType.Project, null, null))).Value!;

        var milestoneA = (await milestones.CreateAsync(OwnerA, projectA1.Id, new MilestoneInput("Secret Milestone A", new DateOnly(2026, 12, 10)))).Value!;
        var baselineMissing = await milestones.ListAsync(OwnerB, Guid.NewGuid());
        Assert.Equal(MilestoneOperationStatus.NotFound, baselineMissing.Status);
        Assert.Null(baselineMissing.Value);

        // Owner B attempts every operation against Owner A's Project / Milestone (including mismatched parent with B's own Project).
        var bListA = await milestones.ListAsync(OwnerB, projectA1.Id);
        var bCreateOnA = await milestones.CreateAsync(OwnerB, projectA1.Id, new MilestoneInput("Injected", new DateOnly(2026, 12, 11)));
        var bEditA = await milestones.UpdateAsync(OwnerB, projectA1.Id, milestoneA.Id, new MilestoneInput("Hacked", new DateOnly(2026, 12, 11)));
        var bEditMismatch = await milestones.UpdateAsync(OwnerB, projectB.Id, milestoneA.Id, new MilestoneInput("Hacked", new DateOnly(2026, 12, 11)));
        var bToggleA = await milestones.SetCompletionAsync(OwnerB, projectA1.Id, milestoneA.Id, true);
        var bToggleMismatch = await milestones.SetCompletionAsync(OwnerB, projectB.Id, milestoneA.Id, true);
        var bDeleteA = await milestones.DeleteAsync(OwnerB, projectA1.Id, milestoneA.Id);
        var bDeleteMismatch = await milestones.DeleteAsync(OwnerB, projectB.Id, milestoneA.Id);

        // Owner A attempts to use milestoneA under Owner A's second Project.
        var aEditMismatch = await milestones.UpdateAsync(OwnerA, projectA2.Id, milestoneA.Id, new MilestoneInput("Wrong Parent", new DateOnly(2026, 12, 11)));
        var aToggleMismatch = await milestones.SetCompletionAsync(OwnerA, projectA2.Id, milestoneA.Id, true);
        var aDeleteMismatch = await milestones.DeleteAsync(OwnerA, projectA2.Id, milestoneA.Id);

        Assert.Equal(MilestoneOperationStatus.NotFound, bListA.Status);
        Assert.Null(bListA.Value);
        Assert.Equal(baselineMissing.ErrorMessage, bListA.ErrorMessage);

        foreach (var summaryResult in new[] { bCreateOnA, bEditA, bEditMismatch, bToggleA, bToggleMismatch, aEditMismatch, aToggleMismatch })
        {
            Assert.Equal(MilestoneOperationStatus.NotFound, summaryResult.Status);
            Assert.Null(summaryResult.Value);
            Assert.Equal(baselineMissing.ErrorMessage, summaryResult.ErrorMessage);
        }

        foreach (var deleteResult in new[] { bDeleteA, bDeleteMismatch, aDeleteMismatch })
        {
            Assert.Equal(MilestoneOperationStatus.NotFound, deleteResult.Status);
            Assert.False(deleteResult.Value);
            Assert.Equal(baselineMissing.ErrorMessage, deleteResult.ErrorMessage);
        }

        // Owner A's milestone remains completely untouched.
        var verifyA1 = await milestones.ListAsync(OwnerA, projectA1.Id);
        var persisted = Assert.Single(verifyA1.Value!.Milestones);
        Assert.Equal(milestoneA, persisted);
        Assert.Empty((await milestones.ListAsync(OwnerA, projectA2.Id)).Value!.Milestones);
        Assert.Empty((await milestones.ListAsync(OwnerB, projectB.Id)).Value!.Milestones);
    }

    [Fact]
    public async Task DeletingParentProjectCascadesTasksAndMilestonesOnly()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var targetA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Delete Me", WorkItemType.Project, null, null))).Value!;
        var keepA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Keep Project A", WorkItemType.Project, null, null))).Value!;
        var keepB = (await workItems.CreateAsync(OwnerB, new WorkItemInput("Keep Project B", WorkItemType.Project, null, null))).Value!;

        Assert.True((await tasks.CreateAsync(OwnerA, targetA.Id, new TaskItemInput("Target Task"))).Succeeded);
        Assert.True((await milestones.CreateAsync(OwnerA, targetA.Id, new MilestoneInput("Target Milestone", new DateOnly(2026, 12, 10)))).Succeeded);

        var keepTaskA = (await tasks.CreateAsync(OwnerA, keepA.Id, new TaskItemInput("Keep Task A"))).Value!;
        var keepMilestoneA = (await milestones.CreateAsync(OwnerA, keepA.Id, new MilestoneInput("Keep Milestone A", new DateOnly(2026, 12, 11)))).Value!;
        var keepTaskB = (await tasks.CreateAsync(OwnerB, keepB.Id, new TaskItemInput("Keep Task B"))).Value!;
        var keepMilestoneB = (await milestones.CreateAsync(OwnerB, keepB.Id, new MilestoneInput("Keep Milestone B", new DateOnly(2026, 12, 12)))).Value!;

        var deleted = await workItems.DeleteAsync(OwnerA, targetA.Id);
        Assert.True(deleted.Succeeded);

        await using var db = await store.CreateDbContextAsync();
        Assert.Equal(0, await db.TaskItems.CountAsync(t => t.WorkItemId == targetA.Id));
        Assert.Equal(0, await db.Milestones.CountAsync(m => m.WorkItemId == targetA.Id));

        var remainingTaskIds = (await db.TaskItems.Select(t => t.Id).ToListAsync()).ToHashSet();
        Assert.Equal(2, remainingTaskIds.Count);
        Assert.Contains(keepTaskA.Id, remainingTaskIds);
        Assert.Contains(keepTaskB.Id, remainingTaskIds);

        var remainingMilestoneIds = (await db.Milestones.Select(m => m.Id).ToListAsync()).ToHashSet();
        Assert.Equal(2, remainingMilestoneIds.Count);
        Assert.Contains(keepMilestoneA.Id, remainingMilestoneIds);
        Assert.Contains(keepMilestoneB.Id, remainingMilestoneIds);
    }

    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        private int _triggered;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _triggered, 1, 0) == 0)
            {
                await action();
            }

            return result;
        }
    }
}
