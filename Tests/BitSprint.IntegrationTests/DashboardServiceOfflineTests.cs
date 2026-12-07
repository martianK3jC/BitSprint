using BitSprint.Models;
using BitSprint.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Fixture = BitSprint.IntegrationTests.DashboardBrowserOfflineTests;
using Store = BitSprint.IntegrationTests.WorkItemServiceOfflineTests.InMemoryWorkItemStore;

namespace BitSprint.IntegrationTests;

public sealed class DashboardServiceOfflineTests
{
    [Fact]
    public async Task ReadsExactOwnerTotalsAndOnlyEligibleProjectDeadlines()
    {
        await using var store = await Store.CreateAsync(Fixture.OwnerA, Fixture.OwnerB, Fixture.EmptyOwner);
        await Fixture.SeedAsync(store);
        await using (var db = store.CreateDbContext())
        {
            var assignment = db.WorkItems.Single(w => w.Type == WorkItemType.Assignment);
            db.TaskItems.Add(Fixture.Task(assignment, "Invalid Assignment task", -1, WorkTaskStatus.InProgress));
            db.Milestones.Add(Fixture.Milestone(assignment, "Invalid Assignment milestone", true));
            await db.SaveChangesAsync();
        }

        var service = CreateService(store, new TestClock(Fixture.UtcNow));
        var a = await ReadAsync(service, Fixture.OwnerA);
        Assert.Equal(2, a.ProjectCount);
        Assert.Equal(1, a.AssignmentCount);
        Assert.Equal(new DashboardTaskProgress(4, 1, 25), a.TaskProgress);
        Assert.Equal(new MilestoneCounts(2, 1), a.Milestones);
        Assert.Equal(("A Overdue", "Overdue", Fixture.Today.AddDays(-1)), Describe(Assert.Single(a.Overdue)));
        Assert.Equal([("A Today", "Due Today", Fixture.Today), ("A Soon", "Due Soon", Fixture.Today.AddDays(3))],
            a.DueTodayAndLater.Select(Describe));
        Assert.All(a.Overdue.Concat(a.DueTodayAndLater), row => Assert.Equal(new string('A', 96), row.ProjectTitle));

        var b = await ReadAsync(service, Fixture.OwnerB);
        Assert.Equal(1, b.ProjectCount);
        Assert.Equal(0, b.AssignmentCount);
        Assert.Equal(new DashboardTaskProgress(3, 0, 0), b.TaskProgress);
        Assert.Equal(new MilestoneCounts(1, 0), b.Milestones);
        Assert.Equal(("B Overdue", "Overdue", Fixture.Today.AddDays(-1)), Describe(Assert.Single(b.Overdue)));
        Assert.Equal(("B Upcoming", "Upcoming", Fixture.Today.AddDays(5)), Describe(Assert.Single(b.DueTodayAndLater)));

        var empty = await ReadAsync(service, Fixture.EmptyOwner);
        Assert.Equal(0, empty.ProjectCount);
        Assert.Equal(0, empty.AssignmentCount);
        Assert.Equal(new DashboardTaskProgress(0, 0, 0), empty.TaskProgress);
        Assert.Equal(new MilestoneCounts(0, 0), empty.Milestones);
        Assert.Empty(empty.Overdue);
        Assert.Empty(empty.DueTodayAndLater);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task MissingIdentityIsDeniedBeforeOpeningAContext(string? owner)
    {
        var factoryCalls = 0;
        var factory = new WorkItemServiceOfflineTests.FaultingDbContextFactory(() =>
        {
            factoryCalls++;
            return new InvalidOperationException("Unexpected dashboard context");
        });
        var service = new DashboardService(factory, new TestClock(), NullLogger<DashboardService>.Instance);
        var outcome = await service.ReadAsync(owner);
        Assert.Equal(DashboardReadStatus.Denied, outcome.Status);
        Assert.Null(outcome.Summary);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task UsesManilaMidnightAndStableBoardTieBreaks()
    {
        await using var store = await Store.CreateAsync(Fixture.OwnerA);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 7, 15, 59, 59, TimeSpan.Zero));
        await using (var db = store.CreateDbContext())
        {
            var project = Fixture.Project(Fixture.OwnerA, "Ordering Project");
            var low = Fixture.Task(project, "Low", 0);
            low.Priority = WorkTaskPriority.Low;
            var olderHigh = Fixture.Task(project, "Older high", 0);
            olderHigh.Priority = WorkTaskPriority.High;
            olderHigh.CreatedAtUtc = Fixture.UtcNow.AddMinutes(-1);
            var first = Fixture.Task(project, "First", 0);
            first.Priority = WorkTaskPriority.High;
            first.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
            var second = Fixture.Task(project, "Second", 0);
            second.Priority = WorkTaskPriority.High;
            second.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
            db.TaskItems.AddRange(low, olderHigh, first, second,
                Fixture.Task(project, "Day three", 3),
                Fixture.Task(project, "Day four", 4),
                Fixture.Task(project, "Past Done", -1, WorkTaskStatus.Done));
            await db.SaveChangesAsync();
        }

        var service = CreateService(store, clock);
        var before = await ReadAsync(service, Fixture.OwnerA);
        Assert.Empty(before.Overdue);
        Assert.Equal(["First", "Second", "Older high", "Low", "Day three", "Day four"],
            before.DueTodayAndLater.Select(row => row.TaskTitle));
        Assert.Equal(["Due Today", "Due Today", "Due Today", "Due Today", "Due Soon", "Upcoming"],
            before.DueTodayAndLater.Select(row => row.UrgencyLabel));

        clock.Advance(TimeSpan.FromSeconds(1));
        var after = await ReadAsync(service, Fixture.OwnerA);
        Assert.Equal(["First", "Second", "Older high", "Low"], after.Overdue.Select(row => row.TaskTitle));
        Assert.All(after.Overdue, row => Assert.Equal("Overdue", row.UrgencyLabel));
        Assert.Equal(["Due Soon", "Due Soon"], after.DueTodayAndLater.Select(row => row.UrgencyLabel));
        Assert.Equal(before.TaskProgress, after.TaskProgress);
    }

    private static DashboardService CreateService(Store store, TestClock clock) =>
        new(store, clock, NullLogger<DashboardService>.Instance);

    private static async Task<DashboardSummary> ReadAsync(DashboardService service, string owner)
    {
        var outcome = await service.ReadAsync(owner);
        Assert.Equal(DashboardReadStatus.Success, outcome.Status);
        return Assert.IsType<DashboardSummary>(outcome.Summary);
    }

    private static (string, string, DateOnly) Describe(DashboardDeadline row) =>
        (row.TaskTitle, row.UrgencyLabel, row.DueDate);
}
