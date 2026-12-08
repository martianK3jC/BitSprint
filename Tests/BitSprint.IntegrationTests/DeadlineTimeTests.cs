using BitSprint.Models;
using BitSprint.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class DeadlineTimeTests
{
    private static readonly DateOnly Today = new(2026, 12, 7);
    private static readonly TimeOnly Morning = new(9, 30);
    private static readonly TimeOnly Afternoon = new(17, 45);

    [Fact]
    public void OptionalTimesRequireDatesAndMinutePrecision()
    {
        Assert.False(WorkItemValidator.ValidateAndNormalize(new("Project", WorkItemType.Project, null, null, Morning)).IsValid);
        Assert.False(TaskItemValidator.ValidateAndNormalize(new("Task", DueTime: Morning)).IsValid);
        Assert.False(MilestoneValidator.ValidateAndNormalize(new("Milestone", null, Morning)).IsValid);
        var seconds = new TimeOnly(9, 30, 1);
        Assert.False(WorkItemValidator.ValidateAndNormalize(new("Project", WorkItemType.Project, null, Today, seconds)).IsValid);
        Assert.False(TaskItemValidator.ValidateAndNormalize(new("Task", DueDate: Today, DueTime: seconds)).IsValid);
        Assert.False(MilestoneValidator.ValidateAndNormalize(new("Milestone", Today, seconds)).IsValid);
        Assert.Null(WorkItemValidator.ValidateAndNormalize(new("Project", WorkItemType.Project, null, Today)).Normalized!.DueTime);
        Assert.Equal(Morning, TaskItemValidator.ValidateAndNormalize(new("Task", DueDate: Today, DueTime: Morning)).Normalized!.DueTime);
        Assert.Equal(Afternoon, MilestoneValidator.ValidateAndNormalize(new("Milestone", Today, Afternoon)).Normalized!.TargetTime);
    }

    [Fact]
    public void DateOnlyAndCompletionRulesArePreservedAndTimedDeadlinesUseManilaTime()
    {
        var now = WorkItemValidator.GetManilaNow(new FixedClock());
        Assert.Equal(new DateTime(2026, 12, 7, 10, 0, 0), now);
        Assert.Equal(TaskUrgency.Overdue, TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, Today, Morning, now).Urgency);
        Assert.Equal(TaskUrgency.DueToday, TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, Today, Afternoon, now).Urgency);
        Assert.Equal(TaskUrgency.DueToday, TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, Today, null, now).Urgency);
        Assert.Equal(TaskUrgency.DueToday, TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, Today, new TimeOnly(10, 0), now).Urgency);
        Assert.Equal(TaskUrgency.Overdue, TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, Today, new TimeOnly(10, 0), now.AddSeconds(1)).Urgency);
        Assert.Equal(TaskUrgency.Completed, TaskItemValidator.ComputeUrgency(WorkTaskStatus.Done, Today, Morning, now).Urgency);
        Assert.Equal(MilestoneState.Overdue, MilestoneValidator.ComputeState(false, Today, Morning, now).State);
        Assert.Equal(MilestoneState.Upcoming, MilestoneValidator.ComputeState(false, Today, null, now).State);
        Assert.Equal(MilestoneState.Completed, MilestoneValidator.ComputeState(true, Today, Morning, now).State);
        Assert.EndsWith("12:00 AM", DeadlineTime.Format(Today, new TimeOnly(0, 0)));
        Assert.EndsWith("12:00 PM", DeadlineTime.Format(Today, new TimeOnly(12, 0)));
        Assert.Equal("2026-12-07T17:45", DeadlineTime.ToIso(Today, Afternoon));
        Assert.Equal("2026-12-07", DeadlineTime.ToIso(Today, null));
    }

    [Fact]
    public async Task TimesRoundTripThroughAllServicesAndCanBeRemoved()
    {
        const string owner = "deadline-owner";
        await using var store = await WorkItemServiceOfflineTests.InMemoryWorkItemStore.CreateAsync(owner);
        var clock = new FixedClock();
        var workItems = new WorkItemService(store, clock, NullLogger<WorkItemService>.Instance);
        var tasks = new TaskItemService(store, clock, NullLogger<TaskItemService>.Instance);
        var milestones = new MilestoneService(store, clock, NullLogger<MilestoneService>.Instance);
        var dashboard = new DashboardService(store, clock, NullLogger<DashboardService>.Instance);

        var project = (await workItems.CreateAsync(owner, new("Project", WorkItemType.Project, null, Today, Afternoon))).Value!;
        var assignment = (await workItems.CreateAsync(owner, new("Assignment", WorkItemType.Assignment, null, Today, Morning))).Value!;
        var task = (await tasks.CreateAsync(owner, project.Id, new("Morning task", DueDate: Today, DueTime: Morning))).Value!;
        var dateOnly = (await tasks.CreateAsync(owner, project.Id, new("Date only", DueDate: Today))).Value!;
        var later = (await tasks.CreateAsync(owner, project.Id, new("Afternoon task", DueDate: Today, DueTime: Afternoon))).Value!;
        var milestone = (await milestones.CreateAsync(owner, project.Id, new("Milestone", Today, Morning))).Value!;
        Assert.Equal(Afternoon, (await workItems.GetByIdAsync(owner, project.Id)).Value!.DueTime);
        Assert.Equal(Morning, (await workItems.GetByIdAsync(owner, assignment.Id)).Value!.DueTime);
        Assert.Equal(Afternoon, (await workItems.ListAsync(owner)).Value!.Single(x => x.Id == project.Id).DueTime);
        var board = (await tasks.GetBoardAsync(owner, project.Id, new TaskBoardFilter(SortByDueDate: true))).Value!;
        Assert.Equal(new[] { task.Id, later.Id, dateOnly.Id }, board.Tasks.Select(x => x.Id));
        Assert.Equal(Morning, board.Tasks[0].DueTime);
        Assert.Equal(TaskUrgency.Overdue, board.Tasks[0].Urgency);
        var milestoneRead = Assert.Single((await milestones.ListAsync(owner, project.Id)).Value!.Milestones);
        Assert.Equal(Morning, milestoneRead.TargetTime);
        Assert.Equal(MilestoneState.Overdue, milestoneRead.State);
        var summary = (await dashboard.ReadAsync(owner)).Summary!;
        Assert.Equal(Morning, Assert.Single(summary.Overdue).DueTime);
        Assert.Equal(new[] { later.Id, dateOnly.Id }, summary.DueTodayAndLater.Select(x => x.TaskId));

        Assert.True((await workItems.UpdateAsync(owner, project.Id, new("Project", WorkItemType.Project, null, null))).Succeeded);
        Assert.True((await tasks.UpdateAsync(owner, project.Id, task.Id, new("Morning task", DueDate: Today))).Succeeded);
        Assert.True((await milestones.UpdateAsync(owner, project.Id, milestone.Id, new("Milestone", Today))).Succeeded);
        Assert.Null((await workItems.GetByIdAsync(owner, project.Id)).Value!.DueTime);
        Assert.Null((await workItems.GetByIdAsync(owner, project.Id)).Value!.DueDate);
        var after = (await tasks.GetBoardAsync(owner, project.Id)).Value!.Tasks.Single(x => x.Id == task.Id);
        Assert.Null(after.DueTime);
        Assert.Equal(TaskUrgency.DueToday, after.Urgency);
        Assert.Null(Assert.Single((await milestones.ListAsync(owner, project.Id)).Value!.Milestones).TargetTime);
        Assert.Empty((await dashboard.ReadAsync(owner)).Summary!.Overdue);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);
    }
}
