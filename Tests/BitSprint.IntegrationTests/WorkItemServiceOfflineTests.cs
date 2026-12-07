using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class WorkItemServiceOfflineTests
{
    private const string OwnerA = "owner-a-0001";
    private const string OwnerB = "owner-b-0002";

    [Fact]
    public async Task SeparateOwnersStayIsolatedAndCrossAccountOrMissingRequestsReturnIdenticalNotFound()
    {
        await using var db = await InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock();
        var service = new WorkItemService(db, clock, NullLogger<WorkItemService>.Instance);

        var createdA = await service.CreateAsync(
            OwnerA,
            new WorkItemInput("Secret Project A", WorkItemType.Project, "Private A notes", new DateOnly(2026, 12, 11)));
        var createdB = await service.CreateAsync(
            OwnerB,
            new WorkItemInput("Assignment B", WorkItemType.Assignment, "Private B notes", new DateOnly(2026, 12, 15)));

        Assert.True(createdA.Succeeded);
        Assert.True(createdB.Succeeded);

        // Account B's list contains only B's item (All and filtered)
        var listB = await service.ListAsync(OwnerB);
        Assert.Single(listB.Value!);
        Assert.Equal(createdB.Value!.Id, listB.Value![0].Id);
        Assert.DoesNotContain(listB.Value, item => item.Id == createdA.Value!.Id);

        var projectsB = await service.ListAsync(OwnerB, WorkItemType.Project);
        Assert.Empty(projectsB.Value!);

        // Delete a separate item owned by A to test already-deleted parity too
        var deletedItemA = await service.CreateAsync(OwnerA, new WorkItemInput("Temp A", WorkItemType.Assignment, null, null));
        Assert.True((await service.DeleteAsync(OwnerA, deletedItemA.Value!.Id)).Succeeded);

        var missingId = Guid.NewGuid();
        var crossUserGet = await service.GetByIdAsync(OwnerB, createdA.Value!.Id);
        var missingGet = await service.GetByIdAsync(OwnerB, missingId);
        var alreadyDeletedGet = await service.GetByIdAsync(OwnerA, deletedItemA.Value.Id);

        Assert.Equal(WorkItemOperationStatus.NotFound, crossUserGet.Status);
        Assert.Equal(missingGet.Status, crossUserGet.Status);
        Assert.Equal(alreadyDeletedGet.Status, crossUserGet.Status);
        Assert.Equal(missingGet.ErrorMessage, crossUserGet.ErrorMessage);
        Assert.Null(crossUserGet.Value);

        var crossUserUpdate = await service.UpdateAsync(
            OwnerB,
            createdA.Value.Id,
            new WorkItemInput("Tampered Title", WorkItemType.Assignment, "Tampered", null));
        var missingUpdate = await service.UpdateAsync(
            OwnerB,
            missingId,
            new WorkItemInput("Tampered Title", WorkItemType.Assignment, "Tampered", null));

        Assert.Equal(WorkItemOperationStatus.NotFound, crossUserUpdate.Status);
        Assert.Equal(missingUpdate.ErrorMessage, crossUserUpdate.ErrorMessage);

        var crossUserDelete = await service.DeleteAsync(OwnerB, createdA.Value.Id);
        var alreadyDeletedDelete = await service.DeleteAsync(OwnerA, deletedItemA.Value.Id);

        Assert.Equal(WorkItemOperationStatus.NotFound, crossUserDelete.Status);
        Assert.Equal(alreadyDeletedDelete.ErrorMessage, crossUserDelete.ErrorMessage);
        Assert.False(crossUserDelete.Value);

        // Verify Account A's item is completely unchanged
        var verifyA = await service.GetByIdAsync(OwnerA, createdA.Value.Id);
        Assert.Equal(WorkItemOperationStatus.Success, verifyA.Status);
        Assert.Equal("Secret Project A", verifyA.Value!.Title);
        Assert.Equal(WorkItemType.Project, verifyA.Value.Type);
        Assert.Equal("Private A notes", verifyA.Value.Description);
        Assert.Equal(new DateOnly(2026, 12, 11), verifyA.Value.DueDate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOwnerIdReturnsUnauthorizedWithoutTouchingStore(string? ownerId)
    {
        var faultingFactory = new FaultingDbContextFactory(() => new InvalidOperationException("Store should not be queried."));
        var service = new WorkItemService(faultingFactory, new TestClock(), NullLogger<WorkItemService>.Instance);

        Assert.Equal(WorkItemOperationStatus.Unauthorized, (await service.ListAsync(ownerId)).Status);
        Assert.Equal(WorkItemOperationStatus.Unauthorized, (await service.GetByIdAsync(ownerId, Guid.NewGuid())).Status);
        Assert.Equal(WorkItemOperationStatus.Unauthorized, (await service.CreateAsync(ownerId, new WorkItemInput("T", WorkItemType.Project, null, null))).Status);
        Assert.Equal(WorkItemOperationStatus.Unauthorized, (await service.UpdateAsync(ownerId, Guid.NewGuid(), new WorkItemInput("T", WorkItemType.Project, null, null))).Status);
        Assert.Equal(WorkItemOperationStatus.Unauthorized, (await service.DeleteAsync(ownerId, Guid.NewGuid())).Status);
    }

    [Fact]
    public async Task CreateListFilterOrderUpdateAndDeleteWorkItemsForOwner()
    {
        await using var db = await InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var service = new WorkItemService(db, clock, NullLogger<WorkItemService>.Instance);

        var createProject = await service.CreateAsync(
            OwnerA,
            new WorkItemInput("  CSIT321 Final Project  ", WorkItemType.Project, "  Build MVP  ", new DateOnly(2026, 12, 11)));

        Assert.Equal(WorkItemOperationStatus.Success, createProject.Status);
        Assert.NotNull(createProject.Value);
        Assert.Equal("CSIT321 Final Project", createProject.Value!.Title);
        Assert.Equal("Build MVP", createProject.Value.Description);
        Assert.Equal(new DateOnly(2026, 12, 11), createProject.Value.DueDate);
        Assert.Equal(clock.GetUtcNow(), createProject.Value.CreatedAtUtc);

        clock.Advance(TimeSpan.FromMinutes(5));
        var createAssignment = await service.CreateAsync(
            OwnerA,
            new WorkItemInput("Database Lab 2", WorkItemType.Assignment, "   ", null));

        Assert.Equal(WorkItemOperationStatus.Success, createAssignment.Status);
        Assert.Null(createAssignment.Value!.Description);

        // List All ordered newest-first
        var all = await service.ListAsync(OwnerA);
        Assert.Equal(WorkItemOperationStatus.Success, all.Status);
        Assert.Equal(2, all.Value!.Count);
        Assert.Equal(createAssignment.Value.Id, all.Value[0].Id);
        Assert.Equal(createProject.Value.Id, all.Value[1].Id);

        // Filter by Project and Assignment
        var projectsOnly = await service.ListAsync(OwnerA, WorkItemType.Project);
        Assert.Single(projectsOnly.Value!);
        Assert.Equal(createProject.Value.Id, projectsOnly.Value![0].Id);

        var assignmentsOnly = await service.ListAsync(OwnerA, WorkItemType.Assignment);
        Assert.Single(assignmentsOnly.Value!);
        Assert.Equal(createAssignment.Value.Id, assignmentsOnly.Value![0].Id);

        // GetById & Update
        clock.Advance(TimeSpan.FromMinutes(10));
        var updated = await service.UpdateAsync(
            OwnerA,
            createProject.Value.Id,
            new WorkItemInput("CSIT321 Capstone", WorkItemType.Project, "Updated scope", new DateOnly(2026, 12, 12)));

        Assert.Equal(WorkItemOperationStatus.Success, updated.Status);
        Assert.Equal("CSIT321 Capstone", updated.Value!.Title);
        Assert.Equal(new DateOnly(2026, 12, 12), updated.Value.DueDate);
        Assert.Equal(createProject.Value.CreatedAtUtc, updated.Value.CreatedAtUtc);
        Assert.Equal(clock.GetUtcNow(), updated.Value.UpdatedAtUtc);

        var fetched = await service.GetByIdAsync(OwnerA, createProject.Value.Id);
        Assert.Equal(WorkItemOperationStatus.Success, fetched.Status);
        Assert.Equal("CSIT321 Capstone", fetched.Value!.Title);

        // Delete and verify absence
        var deleted = await service.DeleteAsync(OwnerA, createProject.Value.Id);
        Assert.Equal(WorkItemOperationStatus.Success, deleted.Status);
        Assert.True(deleted.Value);

        var afterDelete = await service.GetByIdAsync(OwnerA, createProject.Value.Id);
        Assert.Equal(WorkItemOperationStatus.NotFound, afterDelete.Status);

        var remaining = await service.ListAsync(OwnerA);
        Assert.Single(remaining.Value!);
        Assert.Equal(createAssignment.Value.Id, remaining.Value![0].Id);
    }

    [Fact]
    public async Task InvalidInputAndInvalidTypeFilterAreRejectedWithoutWriting()
    {
        await using var db = await InMemoryWorkItemStore.CreateAsync(OwnerA);
        var service = new WorkItemService(db, new TestClock(), NullLogger<WorkItemService>.Instance);

        var invalidCreate = await service.CreateAsync(OwnerA, new WorkItemInput("   ", WorkItemType.Project, null, null));
        Assert.Equal(WorkItemOperationStatus.ValidationFailed, invalidCreate.Status);
        Assert.NotNull(invalidCreate.ValidationErrors);

        var invalidFilter = await service.ListAsync(OwnerA, (WorkItemType)42);
        Assert.Equal(WorkItemOperationStatus.ValidationFailed, invalidFilter.Status);

        var emptyList = await service.ListAsync(OwnerA);
        Assert.Empty(emptyList.Value!);

        // Create a valid item, then verify invalid UpdateAsync leaves persisted fields and UpdatedAtUtc intact
        var clock = new TestClock();
        var timedService = new WorkItemService(db, clock, NullLogger<WorkItemService>.Instance);
        var created = await timedService.CreateAsync(
            OwnerA,
            new WorkItemInput("Original Title", WorkItemType.Project, "Original desc", new DateOnly(2026, 12, 11)));
        Assert.True(created.Succeeded);

        clock.Advance(TimeSpan.FromMinutes(10));
        var invalidUpdate = await timedService.UpdateAsync(
            OwnerA,
            created.Value!.Id,
            new WorkItemInput("   ", WorkItemType.Assignment, "Should not save", new DateOnly(2026, 12, 20)));
        Assert.Equal(WorkItemOperationStatus.ValidationFailed, invalidUpdate.Status);

        var fetched = await timedService.GetByIdAsync(OwnerA, created.Value.Id);
        Assert.True(fetched.Succeeded);
        Assert.Equal("Original Title", fetched.Value!.Title);
        Assert.Equal(WorkItemType.Project, fetched.Value.Type);
        Assert.Equal("Original desc", fetched.Value.Description);
        Assert.Equal(new DateOnly(2026, 12, 11), fetched.Value.DueDate);
        Assert.Equal(created.Value.UpdatedAtUtc, fetched.Value.UpdatedAtUtc);
    }

    [Fact]
    public async Task ConcurrencyExceptionReturnsNotFoundAndSaveDbUpdateExceptionReturnsStorageUnavailable()
    {
        await using var db = await InMemoryWorkItemStore.CreateAsync(OwnerA);
        var clock = new TestClock();
        var seedService = new WorkItemService(db, clock, NullLogger<WorkItemService>.Instance);
        var created = await seedService.CreateAsync(OwnerA, new WorkItemInput("Keep Me", WorkItemType.Project, null, null));
        Assert.True(created.Succeeded);

        var concurrencyFactory = new InterceptingDbContextFactory(
            db,
            new Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor[]
            {
                new ThrowOnSaveInterceptor(() => new DbUpdateConcurrencyException("Simulated concurrent delete"))
            });
        var concurrencyService = new WorkItemService(concurrencyFactory, clock, NullLogger<WorkItemService>.Instance);

        var concurrentUpdate = await concurrencyService.UpdateAsync(
            OwnerA,
            created.Value!.Id,
            new WorkItemInput("Updated", WorkItemType.Project, null, null));
        Assert.Equal(WorkItemOperationStatus.NotFound, concurrentUpdate.Status);

        var concurrentDelete = await concurrencyService.DeleteAsync(OwnerA, created.Value.Id);
        Assert.Equal(WorkItemOperationStatus.NotFound, concurrentDelete.Status);

        var dbUpdateFactory = new InterceptingDbContextFactory(
            db,
            new Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor[]
            {
                new ThrowOnSaveInterceptor(() => new DbUpdateException("Simulated constraint/storage failure"))
            });
        var dbUpdateService = new WorkItemService(dbUpdateFactory, clock, NullLogger<WorkItemService>.Instance);

        var failedUpdate = await dbUpdateService.UpdateAsync(
            OwnerA,
            created.Value.Id,
            new WorkItemInput("Updated", WorkItemType.Project, null, null));
        Assert.Equal(WorkItemOperationStatus.StorageUnavailable, failedUpdate.Status);

        var failedDelete = await dbUpdateService.DeleteAsync(OwnerA, created.Value.Id);
        Assert.Equal(WorkItemOperationStatus.StorageUnavailable, failedDelete.Status);

        // Existing record remains intact
        var stillThere = await seedService.GetByIdAsync(OwnerA, created.Value.Id);
        Assert.True(stillThere.Succeeded);
        Assert.Equal("Keep Me", stillThere.Value!.Title);
    }

    [Fact]
    public async Task ListAsyncPopulatesOwnerScopedTaskProgressForProjectsOnlyAndLeavesAssignmentsNull()
    {
        await using var store = await InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);

        var projectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Project A", WorkItemType.Project, null, null))).Value!;
        var assignmentA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Assignment A", WorkItemType.Assignment, null, null))).Value!;
        var projectB = (await workItems.CreateAsync(OwnerB, new WorkItemInput("Project B", WorkItemType.Project, null, null))).Value!;

        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T1", WorkTaskStatus.Done))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T2", WorkTaskStatus.ToDo))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T3", WorkTaskStatus.ToDo))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T4", WorkTaskStatus.InProgress))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerB, projectB.Id, new TaskItemInput("B1", WorkTaskStatus.Done))).Succeeded);

        var listA = await workItems.ListAsync(OwnerA);
        Assert.True(listA.Succeeded);

        var projectSummaryA = Assert.Single(listA.Value!, item => item.Id == projectA.Id);
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), projectSummaryA.TaskProgress);

        var assignmentSummaryA = Assert.Single(listA.Value!, item => item.Id == assignmentA.Id);
        Assert.Null(assignmentSummaryA.TaskProgress);

        var listB = await workItems.ListAsync(OwnerB);
        Assert.True(listB.Succeeded);
        var projectSummaryB = Assert.Single(listB.Value!, item => item.Id == projectB.Id);
        Assert.Equal(new ProjectTaskProgress(1, 1, 100, "Completed"), projectSummaryB.TaskProgress);
    }

    [Fact]
    public async Task ListAsyncPopulatesOwnerScopedMilestoneCountsForProjectsOnlyAndLeavesTaskProgressUnchanged()
    {
        await using var store = await InMemoryWorkItemStore.CreateAsync(OwnerA, OwnerB);
        var clock = new TestClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);

        var projectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Project A", WorkItemType.Project, null, null))).Value!;
        var emptyProjectA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Empty Project A", WorkItemType.Project, null, null))).Value!;
        var assignmentA = (await workItems.CreateAsync(OwnerA, new WorkItemInput("Assignment A", WorkItemType.Assignment, null, null))).Value!;
        var projectB = (await workItems.CreateAsync(OwnerB, new WorkItemInput("Project B", WorkItemType.Project, null, null))).Value!;

        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T1", WorkTaskStatus.Done))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T2", WorkTaskStatus.ToDo))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T3", WorkTaskStatus.ToDo))).Succeeded);
        Assert.True((await tasks.CreateAsync(OwnerA, projectA.Id, new TaskItemInput("T4", WorkTaskStatus.InProgress))).Succeeded);

        var m1 = (await milestones.CreateAsync(OwnerA, projectA.Id, new MilestoneInput("M1", new DateOnly(2026, 12, 9)))).Value!;
        Assert.True((await milestones.CreateAsync(OwnerA, projectA.Id, new MilestoneInput("M2", new DateOnly(2026, 12, 11)))).Succeeded);
        var mB = (await milestones.CreateAsync(OwnerB, projectB.Id, new MilestoneInput("MB", new DateOnly(2026, 12, 10)))).Value!;
        Assert.True((await milestones.SetCompletionAsync(OwnerB, projectB.Id, mB.Id, true)).Succeeded);

        // Initial: 0/2 milestones, 25% task progress
        var list0 = (await workItems.ListAsync(OwnerA)).Value!;
        var summary0 = Assert.Single(list0, item => item.Id == projectA.Id);
        Assert.Equal(new MilestoneCounts(2, 0), summary0.MilestoneCounts);
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), summary0.TaskProgress);

        var emptySummary = Assert.Single(list0, item => item.Id == emptyProjectA.Id);
        Assert.Equal(new MilestoneCounts(0, 0), emptySummary.MilestoneCounts);

        var assignmentSummary = Assert.Single(list0, item => item.Id == assignmentA.Id);
        Assert.Null(assignmentSummary.MilestoneCounts);
        Assert.Null(assignmentSummary.TaskProgress);

        // Complete M1 => 1/2 milestones, task progress unchanged at 25%
        Assert.True((await milestones.SetCompletionAsync(OwnerA, projectA.Id, m1.Id, true)).Succeeded);
        var summary1 = Assert.Single((await workItems.ListAsync(OwnerA)).Value!, item => item.Id == projectA.Id);
        Assert.Equal(new MilestoneCounts(2, 1), summary1.MilestoneCounts);
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), summary1.TaskProgress);
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), (await tasks.GetBoardAsync(OwnerA, projectA.Id)).Value!.Progress);

        // Reopen M1 => 0/2 milestones, task progress still 25%
        Assert.True((await milestones.SetCompletionAsync(OwnerA, projectA.Id, m1.Id, false)).Succeeded);
        var summary2 = Assert.Single((await workItems.ListAsync(OwnerA)).Value!, item => item.Id == projectA.Id);
        Assert.Equal(new MilestoneCounts(2, 0), summary2.MilestoneCounts);
        Assert.Equal(new ProjectTaskProgress(4, 1, 25, "In Progress"), summary2.TaskProgress);

        // OwnerB only sees OwnerB's milestone count (1/1)
        var summaryB = Assert.Single((await workItems.ListAsync(OwnerB)).Value!, item => item.Id == projectB.Id);
        Assert.Equal(new MilestoneCounts(1, 1), summaryB.MilestoneCounts);
    }

    [Fact]
    public async Task StorageOutageReturnsRecoverableStorageUnavailableWithoutLeakingSecrets()
    {
        var faultingFactory = new FaultingDbContextFactory(() =>
            new NpgsqlException("Host=secret-host.internal;Password=super-secret-value"));
        var service = new WorkItemService(faultingFactory, new TestClock(), NullLogger<WorkItemService>.Instance);

        var listResult = await service.ListAsync(OwnerA);
        var createResult = await service.CreateAsync(OwnerA, new WorkItemInput("Safe Title", WorkItemType.Project, null, null));
        var getResult = await service.GetByIdAsync(OwnerA, Guid.NewGuid());
        var updateResult = await service.UpdateAsync(OwnerA, Guid.NewGuid(), new WorkItemInput("Safe Title", WorkItemType.Project, null, null));
        var deleteResult = await service.DeleteAsync(OwnerA, Guid.NewGuid());

        foreach (var (status, error) in new[]
        {
            (listResult.Status, listResult.ErrorMessage),
            (createResult.Status, createResult.ErrorMessage),
            (getResult.Status, getResult.ErrorMessage),
            (updateResult.Status, updateResult.ErrorMessage),
            (deleteResult.Status, deleteResult.ErrorMessage),
        })
        {
            Assert.Equal(WorkItemOperationStatus.StorageUnavailable, status);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.DoesNotContain("secret-host", error!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("super-secret", error!, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class InMemoryWorkItemStore : IDbContextFactory<PostgresIdentityDbContext>, IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<PostgresIdentityDbContext> _options;

        private InMemoryWorkItemStore(SqliteConnection connection, DbContextOptions<PostgresIdentityDbContext> options)
        {
            _connection = connection;
            _options = options;
        }

        public static async Task<InMemoryWorkItemStore> CreateAsync(params string[] ownerIds)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<PostgresIdentityDbContext>()
                .UseSqlite(connection)
                .Options;

            var store = new InMemoryWorkItemStore(connection, options);
            await using var db = store.CreateDbContext();
            await db.Database.EnsureCreatedAsync();

            foreach (var ownerId in ownerIds)
            {
                db.Users.Add(new ApplicationUser
                {
                    Id = ownerId,
                    UserName = $"user_{ownerId}",
                    NormalizedUserName = $"USER_{ownerId}".ToUpperInvariant(),
                    Email = $"{ownerId}@example.invalid",
                    NormalizedEmail = $"{ownerId}@EXAMPLE.INVALID".ToUpperInvariant(),
                    EmailConfirmed = true,
                });
            }

            await db.SaveChangesAsync();
            return store;
        }

        public PostgresIdentityDbContext CreateDbContext() => new TestSqlitePostgresContext(_options);

        public PostgresIdentityDbContext CreateDbContext(
            Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors,
            Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null)
        {
            var options = new DbContextOptionsBuilder<PostgresIdentityDbContext>()
                .UseSqlite(_connection)
                .AddInterceptors(interceptors)
                .UseLoggerFactory(loggerFactory)
                .Options;
            return new TestSqlitePostgresContext(options);
        }

        public Task<PostgresIdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private sealed class TestSqlitePostgresContext(DbContextOptions<PostgresIdentityDbContext> options)
        : PostgresIdentityDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            // Replace PostgreSQL-only btrim() check constraints and add SQLite DateTimeOffset ordering support
            // for isolated in-memory unit testing (real PostgreSQL constraints are tested in WorkItemPostgresTests).
            var workItemEntity = builder.Entity<WorkItem>().Metadata;
            foreach (var constraint in workItemEntity.GetCheckConstraints().ToList())
            {
                if (constraint.Name is not null)
                {
                    workItemEntity.RemoveCheckConstraint(constraint.Name);
                }
            }

            var taskItemEntity = builder.Entity<TaskItem>().Metadata;
            foreach (var constraint in taskItemEntity.GetCheckConstraints().ToList())
            {
                if (constraint.Name is not null)
                {
                    taskItemEntity.RemoveCheckConstraint(constraint.Name);
                }
            }

            var milestoneEntity = builder.Entity<Milestone>().Metadata;
            foreach (var constraint in milestoneEntity.GetCheckConstraints().ToList())
            {
                if (constraint.Name is not null)
                {
                    milestoneEntity.RemoveCheckConstraint(constraint.Name);
                }
            }

            var utcTicksConverter = new ValueConverter<DateTimeOffset, long>(
                v => v.UtcTicks,
                v => new DateTimeOffset(v, TimeSpan.Zero));
            var nullableUtcTicksConverter = new ValueConverter<DateTimeOffset?, long?>(
                v => v.HasValue ? v.Value.UtcTicks : null,
                v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null);

            builder.Entity<WorkItem>().Property(w => w.CreatedAtUtc).HasConversion(utcTicksConverter);
            builder.Entity<WorkItem>().Property(w => w.UpdatedAtUtc).HasConversion(utcTicksConverter);
            builder.Entity<TaskItem>().Property(t => t.CompletedAtUtc).HasConversion(nullableUtcTicksConverter);
            builder.Entity<TaskItem>().Property(t => t.CreatedAtUtc).HasConversion(utcTicksConverter);
            builder.Entity<TaskItem>().Property(t => t.UpdatedAtUtc).HasConversion(utcTicksConverter);
            builder.Entity<Milestone>().Property(m => m.CompletedAtUtc).HasConversion(nullableUtcTicksConverter);
            builder.Entity<Milestone>().Property(m => m.CreatedAtUtc).HasConversion(utcTicksConverter);
        }
    }

    internal sealed class FaultingDbContextFactory(Func<Exception> exceptionFactory)
        : IDbContextFactory<PostgresIdentityDbContext>
    {
        public PostgresIdentityDbContext CreateDbContext() => throw exceptionFactory();

        public Task<PostgresIdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<PostgresIdentityDbContext>(exceptionFactory());
    }

    internal sealed class InterceptingDbContextFactory(
        InMemoryWorkItemStore innerStore,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
        : IDbContextFactory<PostgresIdentityDbContext>
    {
        public PostgresIdentityDbContext CreateDbContext() => innerStore.CreateDbContext(interceptors);

        public Task<PostgresIdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    internal sealed class ThrowOnSaveInterceptor(Func<Exception> exceptionFactory)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>>(exceptionFactory());
    }
}
