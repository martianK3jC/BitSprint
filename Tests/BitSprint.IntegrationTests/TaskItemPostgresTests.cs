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
public sealed class TaskItemPostgresTests : IAsyncLifetime
{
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
            var taskIds = writes.Tasks.Keys.ToArray();
            var workItemIds = writes.WorkItems.Keys.ToArray();
            var accountIds = accounts.Keys.ToArray();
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
    public async Task ProjectCrudFiltersAndProgressSurviveFreshHost()
    {
        var owner = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var project = await CreateWorkItemAsync(workItems, owner);
        var date = new DateOnly(2026, 12, 7);
        Assert.Equal(new ProjectTaskProgress(0, 0, 0, "Not Started"),
            Saved(await tasks.GetBoardAsync(owner, project)).Progress);

        var undated = Saved(await tasks.CreateAsync(owner, project, new("Undated")));
        Assert.Equal(WorkTaskStatus.ToDo, undated.Status);
        Assert.Equal(WorkTaskPriority.Medium, undated.Priority);
        Assert.Null(undated.CompletedAtUtc);
        var late = Saved(await tasks.CreateAsync(owner, project, new("Later", DueDate: date.AddDays(4))));
        var early = Saved(await tasks.CreateAsync(owner, project, new("Early", DueDate: date)));
        Assert.Equal("Due Today", early.UrgencyLabel);
        clock.Advance(TimeSpan.FromSeconds(1));
        var midnight = Saved(await tasks.GetBoardAsync(owner, project));
        Assert.Equal("Overdue", midnight.Tasks.Single(task => task.Id == early.Id).UrgencyLabel);

        var completed = Saved(await tasks.CreateAsync(owner, project, new("Draft")));
        var published = new TaskItemInput("  Published  ", WorkTaskStatus.InProgress,
            WorkTaskPriority.High, "  Reviewed  ", date);
        var updated = Saved(await tasks.UpdateAsync(owner, project, completed.Id, published));
        Assert.Equal("Published", updated.Title);
        Assert.Equal("Reviewed", updated.Description);
        Assert.Equal(WorkTaskStatus.InProgress, updated.Status);
        Assert.Null(updated.CompletedAtUtc);
        clock.Advance(TimeSpan.FromSeconds(1));
        var doneAt = clock.GetUtcNow();
        var done = Saved(await tasks.MoveStatusAsync(owner, project, completed.Id, WorkTaskStatus.Done));
        Assert.Equal(doneAt, done.CompletedAtUtc);

        await using var restarted = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        using var restartedScope = restarted.Services.CreateScope();
        var restartedTasks = restartedScope.ServiceProvider.GetRequiredService<TaskItemService>();
        var board = Saved(await restartedTasks.GetBoardAsync(owner, project, new(SortByDueDate: true)));
        Assert.Equal(new[] { completed.Id, early.Id, late.Id, undated.Id }, board.Tasks.Select(task => task.Id));
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), board.Progress);
        var persisted = board.Tasks[0];
        Assert.Equal(done, persisted);
        Assert.Equal(date, persisted.DueDate);
        Assert.Equal(WorkTaskStatus.Done, persisted.Status);
        Assert.Equal(WorkTaskPriority.High, persisted.Priority);
        Assert.Equal("Completed", persisted.UrgencyLabel);
        Assert.Equal(doneAt, persisted.CompletedAtUtc);
        Assert.Equal(TimeSpan.Zero, persisted.CompletedAtUtc!.Value.Offset);

        var onlyDone = Saved(await restartedTasks.GetBoardAsync(owner, project, new(WorkTaskStatus.Done)));
        Assert.Equal(completed.Id, Assert.Single(onlyDone.Tasks).Id);
        Assert.Equal(board.Progress, onlyDone.Progress);
        var medium = Saved(await restartedTasks.GetBoardAsync(owner, project,
            new(WorkTaskStatus.ToDo, WorkTaskPriority.Medium, SortByDueDate: true)));
        Assert.Equal(new[] { early.Id, late.Id, undated.Id }, medium.Tasks.Select(task => task.Id));

        var reopened = Saved(await restartedTasks.MoveStatusAsync(owner, project, completed.Id, WorkTaskStatus.ToDo));
        Assert.Null(reopened.CompletedAtUtc);
        Assert.True(Saved(await restartedTasks.DeleteAsync(owner, project, completed.Id)));
        var remaining = Saved(await restartedTasks.GetBoardAsync(owner, project));
        Assert.Equal(new ProjectTaskProgress(3, 0, 0, "Not Started"), remaining.Progress);
        Assert.DoesNotContain(remaining.Tasks, task => task.Id == completed.Id);
    }

    [Fact]
    public async Task AssignmentAndForeignOrMismatchedParentsAreDeniedAndProjectDeleteCascades()
    {
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var project = await CreateWorkItemAsync(workItems, owner);
        var assignment = await CreateWorkItemAsync(workItems, owner, WorkItemType.Assignment);
        var sibling = await CreateWorkItemAsync(workItems, owner);
        var otherProject = await CreateWorkItemAsync(workItems, other);
        var task = Saved(await tasks.CreateAsync(owner, project, new("Owner's task")));
        var otherTask = Saved(await tasks.CreateAsync(other, otherProject, new("Other account task")));
        var missing = await tasks.GetBoardAsync(owner, Guid.NewGuid());
        Assert.Equal(TaskItemOperationStatus.NotFound, missing.Status);
        Assert.Equal(missing, await tasks.GetBoardAsync(owner, assignment));
        Assert.Equal(missing, await tasks.GetBoardAsync(other, project));

        var input = new TaskItemInput("Denied write");
        AssertMissing(await tasks.CreateAsync(other, project, input), missing.ErrorMessage);
        AssertMissing(await tasks.CreateAsync(owner, assignment, input), missing.ErrorMessage);
        foreach (var (account, parent) in new[]
        {
            (other, project), (other, otherProject), (owner, sibling), (owner, assignment),
        })
        {
            AssertMissing(await tasks.UpdateAsync(account, parent, task.Id, input), missing.ErrorMessage);
            AssertMissing(await tasks.MoveStatusAsync(account, parent, task.Id, WorkTaskStatus.Done), missing.ErrorMessage);
            AssertMissing(await tasks.DeleteAsync(account, parent, task.Id), missing.ErrorMessage);
        }

        Assert.Equal(task, Assert.Single(Saved(await tasks.GetBoardAsync(owner, project)).Tasks));
        Assert.Empty(Saved(await tasks.GetBoardAsync(owner, sibling)).Tasks);

        await using var db = await OpenContextAsync(host.Services);
        Assert.True(await db.TaskItems.AnyAsync(row => row.Id == task.Id && row.WorkItemId == project));
        Assert.False(await db.TaskItems.AnyAsync(row => row.WorkItemId == assignment));
        Assert.Equal(WorkItemOperationStatus.Success, (await workItems.DeleteAsync(owner, project)).Status);
        Assert.False(await db.WorkItems.AnyAsync(row => row.Id == project));
        Assert.False(await db.TaskItems.AnyAsync(row => row.Id == task.Id));
        Assert.Equal(otherTask, Assert.Single(Saved(await tasks.GetBoardAsync(other, otherProject)).Tasks));
    }

    [Fact]
    public async Task PostgresRejectsInvalidTaskRowsAndOutageLeavesSavedTaskIntact()
    {
        var owner = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var project = await CreateWorkItemAsync(scope.ServiceProvider.GetRequiredService<WorkItemService>(), owner);
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var saved = Saved(await tasks.CreateAsync(owner, project, new("Survives outage")));

        var probes = new (TaskItemInput Input, Guid Parent, string SqlState, string Constraint)[]
        {
            (new("   "), project, PostgresErrorCodes.CheckViolation, "CK_TaskItems_Title_NotBlank"),
            (new("Probe", Description: "   "), project, PostgresErrorCodes.CheckViolation, "CK_TaskItems_Description_NotBlank"),
            (new("Probe", Status: (WorkTaskStatus)42), project, PostgresErrorCodes.CheckViolation, "CK_TaskItems_Status_Valid"),
            (new("Probe", Priority: (WorkTaskPriority)42), project, PostgresErrorCodes.CheckViolation, "CK_TaskItems_Priority_Valid"),
            (new("Probe"), Guid.NewGuid(), PostgresErrorCodes.ForeignKeyViolation, "FK_TaskItems_WorkItems_WorkItemId"),
        };
        foreach (var (input, parent, state, constraint) in probes)
        {
            await using var db = await OpenContextAsync(host.Services);
            db.TaskItems.Add(new TaskItem
            {
                Id = Guid.CreateVersion7(),
                WorkItemId = parent,
                Title = input.Title!,
                Description = input.Description,
                Status = input.Status,
                Priority = input.Priority,
                CreatedAtUtc = clock.GetUtcNow(),
                UpdatedAtUtc = clock.GetUtcNow(),
            });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(state, postgres.SqlState);
            Assert.Equal(constraint, postgres.ConstraintName);
        }

        await host.WithStorageUnavailableAsync(async (_, services) =>
        {
            using var outageScope = services.CreateScope();
            var outage = outageScope.ServiceProvider.GetRequiredService<TaskItemService>();
            AssertUnavailable(await outage.GetBoardAsync(owner, project));
            AssertUnavailable(await outage.CreateAsync(owner, project, new("Never inserted")));
            AssertUnavailable(await outage.UpdateAsync(owner, project, saved.Id, new("Never updated")));
            AssertUnavailable(await outage.MoveStatusAsync(owner, project, saved.Id, WorkTaskStatus.Done));
            AssertUnavailable(await outage.DeleteAsync(owner, project, saved.Id));
        });

        Assert.Equal(saved, Assert.Single(Saved(await tasks.GetBoardAsync(owner, project)).Tasks));
    }

    [Fact]
    public async Task TaskCreationCannotCommitAfterConcurrentProjectConversion()
    {
        var owner = await CreateOwnerAsync();
        using var scope = host.Services.CreateScope();
        var workItems = scope.ServiceProvider.GetRequiredService<WorkItemService>();
        var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
        var project = await CreateWorkItemAsync(workItems, owner);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        WorkItemOperationStatus? conversion = null;

        // Task creation has read the Project, but its INSERT has not reached PostgreSQL yet.
        writes.BeforeTaskInsert = async () =>
        {
            var converted = await workItems.UpdateAsync(owner, project, new("Converted", WorkItemType.Assignment, null, null),
                timeout.Token);
            conversion = converted.Status;
        };
        var creation = await tasks.CreateAsync(owner, project, new("Racing task"), timeout.Token);

        Assert.Equal(WorkItemOperationStatus.Success, conversion);
        Assert.Equal(TaskItemOperationStatus.StorageUnavailable, creation.Status);
        Assert.Equal(TaskItemOperationStatus.NotFound, (await tasks.GetBoardAsync(owner, project)).Status);
        await using var db = await OpenContextAsync(host.Services);
        var item = await db.WorkItems.SingleAsync(row => row.Id == project && row.OwnerId == owner);
        Assert.Equal(WorkItemType.Assignment, item.Type);
        Assert.False(await db.TaskItems.AnyAsync(row => row.WorkItemId == project));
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
        WorkItemService service, string owner, WorkItemType type = WorkItemType.Project)
    {
        var result = await service.CreateAsync(owner, new WorkItemInput("Task test parent", type, null, null));
        Assert.Equal(WorkItemOperationStatus.Success, result.Status);
        return result.Value!.Id;
    }

    private static Task<PostgresIdentityDbContext> OpenContextAsync(IServiceProvider services) =>
        services.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>().CreateDbContextAsync();

    private static T Saved<T>(TaskItemOperationResult<T> result)
    {
        Assert.Equal(TaskItemOperationStatus.Success, result.Status);
        return result.Value!;
    }

    private static void AssertMissing<T>(TaskItemOperationResult<T> result, string? expectedMessage)
    {
        Assert.Equal(TaskItemOperationStatus.NotFound, result.Status);
        Assert.Equal(expectedMessage, result.ErrorMessage);
        Assert.Equal(default, result.Value);
    }

    private static void AssertUnavailable<T>(TaskItemOperationResult<T> result)
    {
        Assert.Equal(TaskItemOperationStatus.StorageUnavailable, result.Status);
        Assert.Equal(TaskItemOperationResult<T>.Unavailable().ErrorMessage, result.ErrorMessage);
        Assert.Equal(default, result.Value);
    }

    private sealed class FixtureWrites : SaveChangesInterceptor
    {
        public ConcurrentDictionary<Guid, Guid> Tasks { get; } = new();
        public ConcurrentDictionary<Guid, string> WorkItems { get; } = new();
        public Func<Task>? BeforeTaskInsert { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            foreach (var entry in tracker.Entries<WorkItem>().Where(entry => entry.State == EntityState.Added))
            {
                WorkItems.TryAdd(entry.Entity.Id, entry.Entity.OwnerId);
            }

            foreach (var entry in tracker.Entries<TaskItem>().Where(entry => entry.State == EntityState.Added))
            {
                Tasks.TryAdd(entry.Entity.Id, entry.Entity.WorkItemId);
                if (BeforeTaskInsert is { } beforeInsert)
                {
                    BeforeTaskInsert = null;
                    await beforeInsert();
                }
            }

            return result;
        }
    }
}
