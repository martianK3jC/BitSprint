using BitSprint.Models;
using BitSprint.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class TaskItemServiceOfflineTests
{
    private const string OwnerA = "task-owner-a";
    private const string OwnerB = "task-owner-b";

    [Fact]
    public async Task ProjectWithTasksCannotBecomeAnAssignment()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var project = (await workItems.CreateAsync(OwnerA, new("Project", WorkItemType.Project, null, null))).Value!;
        var task = (await tasks.CreateAsync(OwnerA, project.Id, new("Keep this task"))).Value!;

        var conversion = await workItems.UpdateAsync(OwnerA, project.Id, new("Rename", WorkItemType.Assignment, null, null));

        Assert.Equal(WorkItemOperationStatus.ValidationFailed, conversion.Status);
        Assert.Contains(nameof(WorkItem.Type), conversion.ValidationErrors!.Keys);
        var persisted = (await workItems.GetByIdAsync(OwnerA, project.Id)).Value!;
        Assert.Equal(WorkItemType.Project, persisted.Type);
        Assert.Equal(project.Title, persisted.Title);
        Assert.Equal(task.Id, Assert.Single((await tasks.GetBoardAsync(OwnerA, project.Id)).Value!.Tasks).Id);

        Assert.True((await tasks.DeleteAsync(OwnerA, project.Id, task.Id)).Succeeded);
        Assert.True((await workItems.UpdateAsync(OwnerA, project.Id, new("Rename", WorkItemType.Assignment, null, null))).Succeeded);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await tasks.CreateAsync(OwnerA, project.Id, new("Cannot add"))).Status);
    }

    [Fact]
    public async Task SameOwnerCannotUseATaskIdWithADifferentProject()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var first = (await workItems.CreateAsync(OwnerA, new("First", WorkItemType.Project, null, null))).Value!;
        var second = (await workItems.CreateAsync(OwnerA, new("Second", WorkItemType.Project, null, null))).Value!;
        var task = (await tasks.CreateAsync(OwnerA, first.Id, new("Keep this task"))).Value!;

        Assert.Equal(TaskItemOperationStatus.NotFound, (await tasks.UpdateAsync(OwnerA, second.Id, task.Id, new("Changed"))).Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await tasks.MoveStatusAsync(OwnerA, second.Id, task.Id, WorkTaskStatus.Done)).Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await tasks.DeleteAsync(OwnerA, second.Id, task.Id)).Status);
        Assert.Equal(task, Assert.Single((await tasks.GetBoardAsync(OwnerA, first.Id)).Value!.Tasks));
        Assert.Empty((await tasks.GetBoardAsync(OwnerA, second.Id)).Value!.Tasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingStatusWritesKeepCompletionTimestampConsistent(bool editTask)
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var project = (await workItems.CreateAsync(OwnerA, new("Project", WorkItemType.Project, null, null))).Value!;
        var task = (await tasks.CreateAsync(OwnerA, project.Id, new("Task"))).Value!;
        var competitor = new BeforeFirstSave(async () =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            var completed = await tasks.MoveStatusAsync(OwnerA, project.Id, task.Id, WorkTaskStatus.Done);
            Assert.Equal(clock.GetUtcNow(), completed.Value!.CompletedAtUtc);
        });
        var racingFactory = new WorkItemServiceOfflineTests.InterceptingDbContextFactory(store, [competitor]);
        var racingTasks = new TaskItemService(racingFactory, clock, NullLogger<TaskItemService>.Instance);

        var result = editTask
            ? await racingTasks.UpdateAsync(OwnerA, project.Id, task.Id, new("Edited", WorkTaskStatus.InProgress))
            : await racingTasks.MoveStatusAsync(OwnerA, project.Id, task.Id, WorkTaskStatus.InProgress);

        Assert.True(result.Succeeded);
        var persisted = Assert.Single((await tasks.GetBoardAsync(OwnerA, project.Id)).Value!.Tasks);
        Assert.Equal(WorkTaskStatus.InProgress, persisted.Status);
        Assert.Null(persisted.CompletedAtUtc);
        Assert.Equal(editTask ? "Edited" : task.Title, persisted.Title);
    }

    private sealed class BeforeFirstSave(Func<Task> onSave) : SaveChangesInterceptor
    {
        private bool _hasRun;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_hasRun)
            {
                _hasRun = true;
                await onSave();
            }

            return result;
        }
    }

    [Fact]
    public async Task ProjectTaskCrudLifecycleTracksCompletedAtUtcAndPreservesPriorityOnMove()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero)); // 2026-12-07 10:00 Manila
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Capstone Project", WorkItemType.Project, null, null))).Value!;

        // Empty board starts at 0% Not Started
        var emptyBoard = await tasks.GetBoardAsync(OwnerA, project.Id);
        Assert.Equal(TaskItemOperationStatus.Success, emptyBoard.Status);
        Assert.Empty(emptyBoard.Value!.Tasks);
        Assert.Equal(new ProjectTaskProgress(0, 0, 0, "Not Started"), emptyBoard.Value.Progress);

        // Create with defaults -> ToDo, Medium, CompletedAtUtc == null
        var created = await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("  Design schema  ", Description: "   "));
        Assert.Equal(TaskItemOperationStatus.Success, created.Status);
        Assert.Equal("Design schema", created.Value!.Title);
        Assert.Null(created.Value.Description);
        Assert.Equal(WorkTaskStatus.ToDo, created.Value.Status);
        Assert.Equal(WorkTaskPriority.Medium, created.Value.Priority);
        Assert.Null(created.Value.CompletedAtUtc);
        Assert.Equal(TaskUrgency.NoDueDate, created.Value.Urgency);

        // Update priority to High + due date + status InProgress
        clock.Advance(TimeSpan.FromMinutes(10));
        var updated = await tasks.UpdateAsync(
            OwnerA,
            project.Id,
            created.Value.Id,
            new TaskItemInput("Design schema v2", WorkTaskStatus.InProgress, WorkTaskPriority.High, "Include FKs", new DateOnly(2026, 12, 9)));
        Assert.Equal(TaskItemOperationStatus.Success, updated.Status);
        Assert.Equal("Design schema v2", updated.Value!.Title);
        Assert.Equal(WorkTaskStatus.InProgress, updated.Value.Status);
        Assert.Equal(WorkTaskPriority.High, updated.Value.Priority);
        Assert.Equal("Include FKs", updated.Value.Description);
        Assert.Equal(new DateOnly(2026, 12, 9), updated.Value.DueDate);
        Assert.Equal(TaskUrgency.DueSoon, updated.Value.Urgency);
        Assert.Null(updated.Value.CompletedAtUtc);

        // Move to Done -> sets CompletedAtUtc, preserves High priority, urgency becomes Completed
        clock.Advance(TimeSpan.FromMinutes(15));
        var doneAt = clock.GetUtcNow();
        var movedDone = await tasks.MoveStatusAsync(OwnerA, project.Id, created.Value.Id, WorkTaskStatus.Done);
        Assert.Equal(TaskItemOperationStatus.Success, movedDone.Status);
        Assert.Equal(WorkTaskStatus.Done, movedDone.Value!.Status);
        Assert.Equal(WorkTaskPriority.High, movedDone.Value.Priority);
        Assert.Equal(doneAt, movedDone.Value.CompletedAtUtc);
        Assert.Equal(TaskUrgency.Completed, movedDone.Value.Urgency);

        // Update while staying Done preserves original CompletedAtUtc
        clock.Advance(TimeSpan.FromMinutes(5));
        var editedWhileDone = await tasks.UpdateAsync(
            OwnerA,
            project.Id,
            created.Value.Id,
            new TaskItemInput("Design schema final", WorkTaskStatus.Done, WorkTaskPriority.High, "Verified", new DateOnly(2026, 12, 9)));
        Assert.Equal(TaskItemOperationStatus.Success, editedWhileDone.Status);
        Assert.Equal(doneAt, editedWhileDone.Value!.CompletedAtUtc);

        // Reopen to ToDo -> clears CompletedAtUtc, preserves High priority
        clock.Advance(TimeSpan.FromMinutes(5));
        var reopened = await tasks.MoveStatusAsync(OwnerA, project.Id, created.Value.Id, WorkTaskStatus.ToDo);
        Assert.Equal(TaskItemOperationStatus.Success, reopened.Status);
        Assert.Equal(WorkTaskStatus.ToDo, reopened.Value!.Status);
        Assert.Equal(WorkTaskPriority.High, reopened.Value.Priority);
        Assert.Null(reopened.Value.CompletedAtUtc);

        // Delete removes task and resets progress
        var deleted = await tasks.DeleteAsync(OwnerA, project.Id, created.Value.Id);
        Assert.Equal(TaskItemOperationStatus.Success, deleted.Status);
        Assert.True(deleted.Value);

        var afterDelete = await tasks.GetBoardAsync(OwnerA, project.Id);
        Assert.Empty(afterDelete.Value!.Tasks);
        Assert.Equal(0, afterDelete.Value.Progress.TotalCount);
    }

    [Fact]
    public async Task FiltersAndDeterministicDueDateSortPlaceUndatedLastWhileKeepingFullProjectProgress()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero));
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Sprint Board", WorkItemType.Project, null, null))).Value!;

        var undatedHigh = (await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Undated High", WorkTaskStatus.ToDo, WorkTaskPriority.High, null, null))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var dec10Low = (await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Dec 10 Low", WorkTaskStatus.ToDo, WorkTaskPriority.Low, null, new DateOnly(2026, 12, 10)))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var dec10High = (await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Dec 10 High", WorkTaskStatus.InProgress, WorkTaskPriority.High, null, new DateOnly(2026, 12, 10)))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var dec06LowOverdue = (await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Dec 6 Overdue Low", WorkTaskStatus.ToDo, WorkTaskPriority.Low, null, new DateOnly(2026, 12, 6)))).Value!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var doneTask = (await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Done Task", WorkTaskStatus.Done, WorkTaskPriority.Medium, null, new DateOnly(2026, 12, 5)))).Value!;

        // DueDate ASC NULLS LAST, Priority DESC, CreatedAtUtc DESC, Id DESC
        var sorted = await tasks.GetBoardAsync(OwnerA, project.Id, new TaskBoardFilter(SortByDueDate: true));
        Assert.Equal(TaskItemOperationStatus.Success, sorted.Status);
        Assert.Equal(
            new[] { doneTask.Id, dec06LowOverdue.Id, dec10High.Id, dec10Low.Id, undatedHigh.Id },
            sorted.Value!.Tasks.Select(t => t.Id).ToArray());

        // Overdue Low task keeps Low priority independently of Overdue urgency
        var overdueSummary = sorted.Value.Tasks.Single(t => t.Id == dec06LowOverdue.Id);
        Assert.Equal(WorkTaskPriority.Low, overdueSummary.Priority);
        Assert.Equal(TaskUrgency.Overdue, overdueSummary.Urgency);

        // Filtered view (Status=ToDo, Priority=Low) filters tasks but keeps full Project progress (1/5 = 20% In Progress)
        var filtered = await tasks.GetBoardAsync(
            OwnerA,
            project.Id,
            new TaskBoardFilter(Status: WorkTaskStatus.ToDo, Priority: WorkTaskPriority.Low, SortByDueDate: true));
        Assert.Equal(TaskItemOperationStatus.Success, filtered.Status);
        Assert.Equal(new[] { dec06LowOverdue.Id, dec10Low.Id }, filtered.Value!.Tasks.Select(t => t.Id).ToArray());
        Assert.Equal(new ProjectTaskProgress(5, 1, 20, "In Progress"), filtered.Value.Progress);
    }

    [Fact]
    public async Task AssignmentParentsCrossAccountAndMismatchedParentIdsReturnIdenticalNeutralNotFound()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var projectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Project A", WorkItemType.Project, null, null))).Value!;
        var assignmentA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Assignment A", WorkItemType.Assignment, null, null))).Value!;
        var projectB = (await workItems.CreateAsync(OwnerB, new WorkItemInput("Project B", WorkItemType.Project, null, null))).Value!;
        var taskA = (await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("Secret Task A"))).Value!;

        var missingProjectId = Guid.NewGuid();
        var missingTaskId = Guid.NewGuid();

        // Assignment parent rejected identically to missing/cross-account Project
        var assignmentBoard = await tasks.GetBoardAsync(OwnerA, assignmentA.Id);
        var crossBoard = await tasks.GetBoardAsync(OwnerB, projectA.Id);
        var missingBoard = await tasks.GetBoardAsync(OwnerB, missingProjectId);
        Assert.Equal(TaskItemOperationStatus.NotFound, assignmentBoard.Status);
        Assert.Equal(missingBoard.Status, assignmentBoard.Status);
        Assert.Equal(missingBoard.Status, crossBoard.Status);
        Assert.Equal(missingBoard.ErrorMessage, assignmentBoard.ErrorMessage);
        Assert.Equal(missingBoard.ErrorMessage, crossBoard.ErrorMessage);

        var assignmentCreate = await tasks.CreateAsync(OwnerA, assignmentA.Id, new TaskItemInput("Should Fail"));
        var crossCreate = await tasks.CreateAsync(OwnerB, projectA.Id, new TaskItemInput("Should Fail"));
        Assert.Equal(TaskItemOperationStatus.NotFound, assignmentCreate.Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, crossCreate.Status);
        Assert.Equal(assignmentCreate.ErrorMessage, crossCreate.ErrorMessage);

        // Mismatched (projectB, taskA) and cross-account (projectA, taskA) mutations return neutral NotFound
        var mismatchedUpdate = await tasks.UpdateAsync(OwnerB, projectB.Id, taskA.Id, new TaskItemInput("Tampered"));
        var crossUpdate = await tasks.UpdateAsync(OwnerB, projectA.Id, taskA.Id, new TaskItemInput("Tampered"));
        var missingUpdate = await tasks.UpdateAsync(OwnerB, projectB.Id, missingTaskId, new TaskItemInput("Tampered"));
        Assert.Equal(TaskItemOperationStatus.NotFound, mismatchedUpdate.Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, crossUpdate.Status);
        Assert.Equal(missingUpdate.ErrorMessage, mismatchedUpdate.ErrorMessage);
        Assert.Equal(missingUpdate.ErrorMessage, crossUpdate.ErrorMessage);

        var mismatchedMove = await tasks.MoveStatusAsync(OwnerB, projectB.Id, taskA.Id, WorkTaskStatus.Done);
        var crossMove = await tasks.MoveStatusAsync(OwnerB, projectA.Id, taskA.Id, WorkTaskStatus.Done);
        Assert.Equal(TaskItemOperationStatus.NotFound, mismatchedMove.Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, crossMove.Status);

        var mismatchedDelete = await tasks.DeleteAsync(OwnerB, projectB.Id, taskA.Id);
        var crossDelete = await tasks.DeleteAsync(OwnerB, projectA.Id, taskA.Id);
        Assert.Equal(TaskItemOperationStatus.NotFound, mismatchedDelete.Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, crossDelete.Status);

        // Account A's task and progress remain intact
        var verifyA = await tasks.GetBoardAsync(OwnerA, projectA.Id);
        Assert.Single(verifyA.Value!.Tasks);
        Assert.Equal("Secret Task A", verifyA.Value.Tasks[0].Title);
        Assert.Equal(WorkTaskStatus.ToDo, verifyA.Value.Tasks[0].Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOwnerIdReturnsUnauthorizedWithoutTouchingStore(string? ownerId)
    {
        var faultingFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() => new InvalidOperationException("Store should not be queried."));
        var service = new TaskItemService(faultingFactory, new TestClock(), NullLogger<TaskItemService>.Instance);

        Assert.Equal(TaskItemOperationStatus.Unauthorized, (await service.GetBoardAsync(ownerId, Guid.NewGuid())).Status);
        Assert.Equal(TaskItemOperationStatus.Unauthorized, (await service.CreateAsync(ownerId, Guid.NewGuid(), new TaskItemInput("T"))).Status);
        Assert.Equal(TaskItemOperationStatus.Unauthorized, (await service.UpdateAsync(ownerId, Guid.NewGuid(), Guid.NewGuid(), new TaskItemInput("T"))).Status);
        Assert.Equal(TaskItemOperationStatus.Unauthorized, (await service.MoveStatusAsync(ownerId, Guid.NewGuid(), Guid.NewGuid(), WorkTaskStatus.Done)).Status);
        Assert.Equal(TaskItemOperationStatus.Unauthorized, (await service.DeleteAsync(ownerId, Guid.NewGuid(), Guid.NewGuid())).Status);
    }

    [Fact]
    public async Task ConcurrencyMapsToNotFoundAndStorageOutageMapsToSanitizedStorageUnavailable()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var seedTasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Resilient Project", WorkItemType.Project, null, null))).Value!;
        var created = (await seedTasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Keep Me"))).Value!;

        var concurrencyFactory = new WorkItemServiceOfflineTests.InterceptingDbContextFactory(
            store,
            [new WorkItemServiceOfflineTests.ThrowOnSaveInterceptor(() => new DbUpdateConcurrencyException("Concurrent delete"))]);
        var concurrencyService = new TaskItemService(concurrencyFactory, clock, NullLogger<TaskItemService>.Instance);

        Assert.Equal(TaskItemOperationStatus.NotFound, (await concurrencyService.UpdateAsync(OwnerA, project.Id, created.Id, new TaskItemInput("Changed"))).Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await concurrencyService.MoveStatusAsync(OwnerA, project.Id, created.Id, WorkTaskStatus.Done)).Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await concurrencyService.DeleteAsync(OwnerA, project.Id, created.Id)).Status);

        var outageFactory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
            new NpgsqlException("Host=secret-db.internal;Password=super-secret-value"));
        var outageService = new TaskItemService(outageFactory, clock, NullLogger<TaskItemService>.Instance);

        foreach (var (status, error) in new[]
        {
            ((await outageService.GetBoardAsync(OwnerA, project.Id)).Status, (await outageService.GetBoardAsync(OwnerA, project.Id)).ErrorMessage),
            ((await outageService.CreateAsync(OwnerA, project.Id, new TaskItemInput("T"))).Status, (await outageService.CreateAsync(OwnerA, project.Id, new TaskItemInput("T"))).ErrorMessage),
            ((await outageService.UpdateAsync(OwnerA, project.Id, created.Id, new TaskItemInput("T"))).Status, (await outageService.UpdateAsync(OwnerA, project.Id, created.Id, new TaskItemInput("T"))).ErrorMessage),
            ((await outageService.MoveStatusAsync(OwnerA, project.Id, created.Id, WorkTaskStatus.Done)).Status, (await outageService.MoveStatusAsync(OwnerA, project.Id, created.Id, WorkTaskStatus.Done)).ErrorMessage),
            ((await outageService.DeleteAsync(OwnerA, project.Id, created.Id)).Status, (await outageService.DeleteAsync(OwnerA, project.Id, created.Id)).ErrorMessage),
        })
        {
            Assert.Equal(TaskItemOperationStatus.StorageUnavailable, status);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.DoesNotContain("secret-db", error!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("super-secret", error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task DeletingParentProjectCascadesChildTaskItems()
    {
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var project = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Cascade Project", WorkItemType.Project, null, null))).Value!;
        var t1 = await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Child 1"));
        var t2 = await tasks.CreateAsync(OwnerA, project.Id, new TaskItemInput("Child 2"));
        Assert.True(t1.Succeeded);
        Assert.True(t2.Succeeded);

        var deleted = await workItems.DeleteAsync(OwnerA, project.Id);
        Assert.True(deleted.Succeeded);

        await using var db = await store.CreateDbContextAsync();
        Assert.Equal(0, await db.TaskItems.CountAsync());
    }
}
