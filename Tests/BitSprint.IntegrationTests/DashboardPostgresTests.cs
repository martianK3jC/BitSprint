using System.Data.Common;
using System.Security.Cryptography;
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
using Xunit.Abstractions;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class DashboardPostgresTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ApprovedTargetUsesVerifyFull()
    {
        await using var host = await FoundationTestHost.CreateAsync();
        var connection = host.Services.GetRequiredService<NpgsqlDataSource>();
        Assert.Equal(SslMode.VerifyFull, new NpgsqlConnectionStringBuilder(connection.ConnectionString).SslMode);
    }

    [Fact]
    public async Task TranslatesFourScopedReadsAndReflectsCommittedChanges()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 15, 59, 59, TimeSpan.Zero));
        var reads = new DashboardReads();
        await using var host = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<PostgresIdentityDbContext>(options => options.AddInterceptors(reads));
        });
        var baseline = await DashboardLiveBaseline.CaptureAsync(host.Services);
        var accounts = new Dictionary<string, string>();
        DashboardLiveFixture? fixture = null;
        try
        {
            var ownerA = await CreateOwnerAsync(host, accounts);
            var ownerB = await CreateOwnerAsync(host, accounts);
            fixture = new DashboardLiveFixture(ownerA, ownerB, clock.GetUtcNow());
            await fixture.SeedAsync(host.Services);

            var a = await ReadAsync(host.Services, reads, ownerA);
            Assert.Equal((2, 1), (a.ProjectCount, a.AssignmentCount));
            Assert.Equal(new DashboardTaskProgress(4, 1, 25), a.TaskProgress);
            Assert.Equal(new MilestoneCounts(2, 1), a.Milestones);
            AssertDeadline(fixture.OverdueA, fixture.ProjectA, "Overdue", Assert.Single(a.Overdue));
            Assert.Collection(a.DueTodayAndLater,
                row => AssertDeadline(fixture.TodayA, fixture.ProjectA, "Due Today", row),
                row => AssertDeadline(fixture.SoonA, fixture.ProjectA, "Due Soon", row));

            var b = await ReadAsync(host.Services, reads, ownerB);
            Assert.Equal((1, 0), (b.ProjectCount, b.AssignmentCount));
            Assert.Equal(new DashboardTaskProgress(3, 0, 0), b.TaskProgress);
            Assert.Equal(new MilestoneCounts(1, 0), b.Milestones);
            AssertDeadline(fixture.OverdueB, fixture.ProjectB, "Overdue", Assert.Single(b.Overdue));
            AssertDeadline(fixture.UpcomingB, fixture.ProjectB, "Upcoming", Assert.Single(b.DueTodayAndLater));

            clock.Advance(TimeSpan.FromSeconds(1));
            var afterMidnight = await ReadAsync(host.Services, reads, ownerA);
            Assert.Collection(afterMidnight.Overdue,
                row => AssertDeadline(fixture.OverdueA, fixture.ProjectA, "Overdue", row),
                row => AssertDeadline(fixture.TodayA, fixture.ProjectA, "Overdue", row));
            AssertDeadline(fixture.SoonA, fixture.ProjectA, "Due Soon", Assert.Single(afterMidnight.DueTodayAndLater));
            Assert.Equal(a.TaskProgress, afterMidnight.TaskProgress);

            using var scope = host.Services.CreateScope();
            var milestones = scope.ServiceProvider.GetRequiredService<MilestoneService>();
            var tasks = scope.ServiceProvider.GetRequiredService<TaskItemService>();
            var milestone = await milestones.SetCompletionAsync(ownerA, fixture.ProjectA.Id, fixture.OpenMilestoneA.Id, true);
            Assert.Equal(MilestoneOperationStatus.Success, milestone.Status);
            var afterMilestone = await ReadAsync(host.Services, reads, ownerA);
            Assert.Equal(new MilestoneCounts(2, 2), afterMilestone.Milestones);
            Assert.Equal(a.TaskProgress, afterMilestone.TaskProgress);

            var task = await tasks.MoveStatusAsync(ownerA, fixture.ProjectA.Id, fixture.OverdueA.Id, WorkTaskStatus.Done);
            Assert.Equal(TaskItemOperationStatus.Success, task.Status);
            var afterTask = await ReadAsync(host.Services, reads, ownerA);
            Assert.Equal(new DashboardTaskProgress(4, 2, 50), afterTask.TaskProgress);
            Assert.Equal(new MilestoneCounts(2, 2), afterTask.Milestones);
            AssertDeadline(fixture.TodayA, fixture.ProjectA, "Overdue", Assert.Single(afterTask.Overdue));
            output.WriteLine("Five successful loads executed four scoped Npgsql reads each through one fresh context per load.");
        }
        finally
        {
            await baseline.CleanUpAsync(host.Services, accounts, fixture);
        }

        output.WriteLine("Exact-ID cleanup preserved all baseline primary-key sets and the tracked SQLite checksum.");
    }

    private static async Task<string> CreateOwnerAsync(FoundationTestHost host, Dictionary<string, string> accounts)
    {
        var fixture = host.NewAccount();
        host.TrackSignup(fixture);
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = fixture.Alias, Email = fixture.Email, EmailConfirmed = true };
        accounts.Add(user.Id, fixture.Alias.ToUpperInvariant());
        Assert.True((await users.CreateAsync(user)).Succeeded, "Could not create a synthetic Identity fixture.");
        return user.Id;
    }

    private static void AssertDeadline(TaskItem task, WorkItem project, string urgency, DashboardDeadline row) =>
        Assert.Equal(new DashboardDeadline(task.Id, task.Title, project.Id, project.Title, task.DueDate!.Value, urgency), row);

    private static async Task<DashboardSummary> ReadAsync(IServiceProvider services, DashboardReads reads, string owner)
    {
        using var scope = services.CreateScope();
        reads.Commands.Clear();
        var result = await scope.ServiceProvider.GetRequiredService<DashboardService>().ReadAsync(owner);
        Assert.Equal(DashboardReadStatus.Success, result.Status);

        Assert.Equal(4, reads.Commands.Count);
        AssertScopedQuery(reads.Commands[0], "WorkItems", owner, SqlShape.Aggregate);
        AssertScopedQuery(reads.Commands[1], "TaskItems", owner, SqlShape.ProjectAggregate);
        AssertScopedQuery(reads.Commands[2], "Milestones", owner, SqlShape.ProjectAggregate);
        AssertScopedQuery(reads.Commands[3], "TaskItems", owner, SqlShape.Deadlines);
        var contextId = Assert.Single(reads.Commands.Select(query => query.ContextId).Distinct());
        Assert.True(reads.Contexts.Add(contextId), "Dashboard reused a previous load’s context.");
        return Assert.IsType<DashboardSummary>(result.Summary);
    }

    private static void AssertScopedQuery(DashboardReads.Query query, string table, string owner, SqlShape shape)
    {
        var where = query.Sql.IndexOf("WHERE", StringComparison.Ordinal);
        Assert.True(query.Sql.StartsWith("SELECT", StringComparison.Ordinal) && where >= 0
            && query.Sql.Contains($"FROM bitsprint.\"{table}\"", StringComparison.Ordinal), "Unexpected dashboard command shape.");
        var predicate = query.Sql[where..];
        Assert.True(query.Parameters.Any(parameter => Equals(parameter.Value, owner)
            && predicate.Contains($".\"OwnerId\" = @{parameter.Name.TrimStart('@', ':')}", StringComparison.Ordinal)), "Missing bound owner predicate.");

        if (shape != SqlShape.Aggregate)
        {
            Assert.True(query.Sql.Contains("JOIN bitsprint.\"WorkItems\"", StringComparison.Ordinal)
                && predicate.Contains(".\"Type\" = 'Project'", StringComparison.Ordinal), "Missing owned Project predicate.");
        }

        if (shape == SqlShape.Deadlines)
        {
            Assert.True(predicate.Contains(".\"Status\" <> 'Done'", StringComparison.Ordinal)
                && predicate.Contains(".\"DueDate\" IS NOT NULL", StringComparison.Ordinal), "Missing deadline eligibility predicates.");
        }
        else
        {
            Assert.True(query.Sql.Contains("GROUP BY", StringComparison.Ordinal)
                && query.Sql.Contains("count(", StringComparison.OrdinalIgnoreCase), "Expected a database-side aggregate.");
        }
    }

    private enum SqlShape { Aggregate, ProjectAggregate, Deadlines }

    private sealed class DashboardReads : DbCommandInterceptor
    {
        internal sealed record Query(string Sql, (string Name, object? Value)[] Parameters, Guid ContextId);
        public List<Query> Commands { get; } = [];
        public HashSet<Guid> Contexts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(new(command.CommandText, command.Parameters.Cast<DbParameter>()
                .Select(parameter => (parameter.ParameterName, parameter.Value)).ToArray(),
                eventData.Context!.ContextId.InstanceId));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

internal sealed class DashboardLiveFixture
{
    public WorkItem ProjectA { get; }
    public WorkItem ProjectB { get; }
    public TaskItem OverdueA { get; }
    public TaskItem TodayA { get; }
    public TaskItem SoonA { get; }
    public TaskItem OverdueB { get; }
    public TaskItem UpcomingB { get; }
    public Milestone OpenMilestoneA { get; }
    private readonly WorkItem[] workItems;
    private readonly TaskItem[] tasks;
    private readonly Milestone[] milestones;

    public DashboardLiveFixture(string ownerA, string ownerB, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime.AddHours(8));
        var tag = Guid.NewGuid().ToString("N")[..8];
        WorkItem Item(string owner, string title, WorkItemType type = WorkItemType.Project) => new()
        {
            Id = Guid.NewGuid(), OwnerId = owner, Title = $"{tag} {title}", Type = type,
            DueDate = type == WorkItemType.Assignment ? today.AddDays(-1) : null,
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        TaskItem TaskAt(WorkItem item, string title, int? offset, WorkTaskStatus status = WorkTaskStatus.ToDo) => new()
        {
            Id = Guid.NewGuid(), WorkItemId = item.Id, Title = $"{tag} {title}", Status = status,
            DueDate = offset is int days ? today.AddDays(days) : null,
            CompletedAtUtc = status == WorkTaskStatus.Done ? now : null, CreatedAtUtc = now, UpdatedAtUtc = now
        };
        Milestone MilestoneAt(WorkItem item, string title, bool complete = false) => new()
        {
            Id = Guid.NewGuid(), WorkItemId = item.Id, Title = $"{tag} {title}", TargetDate = today.AddDays(-1),
            IsCompleted = complete, CompletedAtUtc = complete ? now : null, CreatedAtUtc = now
        };

        var capstone = Item(ownerA, "A Capstone");
        ProjectA = Item(ownerA, new string('A', 90));
        ProjectB = Item(ownerB, "B Studio");
        workItems = [capstone, ProjectA, Item(ownerA, "A Dated Assignment", WorkItemType.Assignment), ProjectB];
        OverdueA = TaskAt(ProjectA, "A Overdue", -1);
        TodayA = TaskAt(ProjectA, "A Today", 0, WorkTaskStatus.InProgress);
        SoonA = TaskAt(ProjectA, "A Soon", 3);
        OverdueB = TaskAt(ProjectB, "B Overdue", -1);
        UpcomingB = TaskAt(ProjectB, "B Upcoming", 5);
        tasks = [TaskAt(capstone, "A Finished", -2, WorkTaskStatus.Done),
            OverdueA, TodayA, SoonA, OverdueB, UpcomingB, TaskAt(ProjectB, "B Undated", null)];
        OpenMilestoneA = MilestoneAt(ProjectA, "A Open Milestone");
        milestones = [MilestoneAt(capstone, "A Finished Milestone", true), OpenMilestoneA, MilestoneAt(ProjectB, "B Open Milestone")];
    }

    public async Task SeedAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>().CreateDbContextAsync();
        db.WorkItems.AddRange(workItems);
        db.TaskItems.AddRange(tasks);
        db.Milestones.AddRange(milestones);
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>().CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var milestone in milestones)
        {
            await db.Milestones.Where(row => row.Id == milestone.Id && row.WorkItemId == milestone.WorkItemId).ExecuteDeleteAsync();
        }
        foreach (var task in tasks)
        {
            await db.TaskItems.Where(row => row.Id == task.Id && row.WorkItemId == task.WorkItemId).ExecuteDeleteAsync();
        }
        foreach (var item in workItems)
        {
            await db.WorkItems.Where(row => row.Id == item.Id && row.OwnerId == item.OwnerId
                && !row.TaskItems.Any() && !row.Milestones.Any()).ExecuteDeleteAsync();
        }
        await transaction.CommitAsync();
    }
}

internal sealed class DashboardLiveBaseline
{
    private readonly string[][] keys;
    private readonly string sqliteHash;

    private DashboardLiveBaseline(string[][] keys, string sqliteHash) =>
        (this.keys, this.sqliteHash) = (keys, sqliteHash);

    public static async Task<DashboardLiveBaseline> CaptureAsync(IServiceProvider services)
    {
        // Compare primary keys in memory. Identity keys and other account data stay out of output.
        var source = services.GetRequiredService<NpgsqlDataSource>();
        await using var command = source.CreateCommand("""
            SELECT
                ARRAY(SELECT "Id" FROM bitsprint."AspNetUsers" ORDER BY "Id"),
                ARRAY(SELECT "Id"::text FROM bitsprint."WorkItems" ORDER BY "Id"),
                ARRAY(SELECT "Id"::text FROM bitsprint."TaskItems" ORDER BY "Id"),
                ARRAY(SELECT "Id"::text FROM bitsprint."Milestones" ORDER BY "Id"),
                ARRAY(SELECT "Id"::text FROM bitsprint."AspNetUserClaims" ORDER BY "Id"),
                ARRAY(SELECT json_build_array("LoginProvider", "ProviderKey")::text FROM bitsprint."AspNetUserLogins"
                      ORDER BY "LoginProvider", "ProviderKey"),
                ARRAY(SELECT json_build_array("UserId", "LoginProvider", "Name")::text FROM bitsprint."AspNetUserTokens"
                      ORDER BY "UserId", "LoginProvider", "Name"),
                ARRAY(SELECT encode("CredentialId", 'hex') FROM bitsprint."AspNetUserPasskeys" ORDER BY "CredentialId")
            """);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var keys = Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldValue<string[]>).ToArray();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BitSprint.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        await using var sqlite = File.OpenRead(Path.Combine(root.FullName, "Data", "app.db"));
        return new DashboardLiveBaseline(keys, Convert.ToHexString(await SHA256.HashDataAsync(sqlite)));
    }

    public bool HasAccount(string id) => keys[0].Contains(id, StringComparer.Ordinal);

    public async Task VerifyAsync(IServiceProvider services)
    {
        var after = await CaptureAsync(services);
        Assert.True(keys.Zip(after.keys).All(pair => pair.First.SequenceEqual(pair.Second, StringComparer.Ordinal)),
            "PostgreSQL primary-key sets differ from baseline.");
        Assert.Equal(sqliteHash, after.sqliteHash);
    }

    public async Task CleanUpAsync(IServiceProvider services,
        IReadOnlyDictionary<string, string> accounts, DashboardLiveFixture? fixture)
    {
        try
        {
            if (fixture is not null)
            {
                await fixture.DeleteAsync(services);
            }

            Assert.False(accounts.Keys.Any(HasAccount), "A cleanup candidate was present in the baseline.");
            await FoundationTestHost.CleanUpSignupsAsync(services, accounts);
        }
        finally
        {
            await VerifyAsync(services);
        }
    }
}
