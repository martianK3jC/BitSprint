using BitSprint.Models;
using BitSprint.Services;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class TaskItemValidatorTests
{
    [Fact]
    public void ValidTaskInputTrimsWhitespaceAndPreservesEnumsAndDateOnly()
    {
        var dueDate = new DateOnly(2026, 12, 12);
        var result = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(
            "  Draft ER diagram  ",
            WorkTaskStatus.InProgress,
            WorkTaskPriority.High,
            "  Include cascade rules  ",
            dueDate));

        Assert.True(result.IsValid);
        Assert.NotNull(result.Normalized);
        Assert.Equal("Draft ER diagram", result.Normalized!.Title);
        Assert.Equal(WorkTaskStatus.InProgress, result.Normalized.Status);
        Assert.Equal(WorkTaskPriority.High, result.Normalized.Priority);
        Assert.Equal("Include cascade rules", result.Normalized.Description);
        Assert.Equal(dueDate, result.Normalized.DueDate);
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    public void BlankOrWhitespaceDescriptionNormalizesToNull(string? description)
    {
        var result = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(
            "Valid Task",
            WorkTaskStatus.ToDo,
            WorkTaskPriority.Medium,
            description,
            null));

        Assert.True(result.IsValid);
        Assert.Null(result.Normalized!.Description);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\n  ")]
    public void BlankOrWhitespaceTitleIsRejected(string? title)
    {
        var result = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(title));

        Assert.False(result.IsValid);
        Assert.Null(result.Normalized);
        Assert.Equal("Task title is required.", result.Errors[nameof(TaskItem.Title)]);
    }

    [Fact]
    public void TitleBoundaryAllowsExact120TrimmedAndRejects121()
    {
        var exact120 = "  " + new string('A', 120) + "  ";
        var ok = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(exact120));
        Assert.True(ok.IsValid);
        Assert.Equal(120, ok.Normalized!.Title.Length);

        var over120 = new string('B', 121);
        var fail = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(over120));
        Assert.False(fail.IsValid);
        Assert.Equal("Task title must be 120 characters or fewer.", fail.Errors[nameof(TaskItem.Title)]);
    }

    [Fact]
    public void DescriptionBoundaryAllowsExact1000TrimmedAndRejects1001()
    {
        var exact1000 = "  " + new string('D', 1000) + "  ";
        var ok = TaskItemValidator.ValidateAndNormalize(new TaskItemInput("Valid", Description: exact1000));
        Assert.True(ok.IsValid);
        Assert.Equal(1000, ok.Normalized!.Description!.Length);

        var over1000 = new string('E', 1001);
        var fail = TaskItemValidator.ValidateAndNormalize(new TaskItemInput("Valid", Description: over1000));
        Assert.False(fail.IsValid);
        Assert.Equal("Description must be 1,000 characters or fewer.", fail.Errors[nameof(TaskItem.Description)]);
    }

    [Fact]
    public void InvalidStatusAndPriorityEnumsAreRejected()
    {
        var result = TaskItemValidator.ValidateAndNormalize(new TaskItemInput(
            "Valid Task",
            (WorkTaskStatus)99,
            (WorkTaskPriority)99));

        Assert.False(result.IsValid);
        Assert.True(result.Errors.ContainsKey(nameof(TaskItem.Status)));
        Assert.True(result.Errors.ContainsKey(nameof(TaskItem.Priority)));
    }

    [Fact]
    public void UrgencyRespectsAsiaManilaMidnightBoundariesAndCompletedOverride()
    {
        // Just before Manila midnight: 2026-12-06 15:59:59 UTC == 2026-12-06 23:59:59 Asia/Manila
        var beforeMidnight = new FixedTimeProvider(new DateTimeOffset(2026, 12, 6, 15, 59, 59, TimeSpan.Zero));
        var manilaDec6 = TaskItemValidator.GetManilaToday(beforeMidnight);
        Assert.Equal(new DateOnly(2026, 12, 6), manilaDec6);

        // At Manila midnight: 2026-12-06 16:00:00 UTC == 2026-12-07 00:00:00 Asia/Manila
        var atMidnight = new FixedTimeProvider(new DateTimeOffset(2026, 12, 6, 16, 0, 0, TimeSpan.Zero));
        var manilaDec7 = TaskItemValidator.GetManilaToday(atMidnight);
        Assert.Equal(new DateOnly(2026, 12, 7), manilaDec7);

        // On Dec 6, Dec 6 is Due Today; one second later on Dec 7, Dec 6 becomes Overdue
        Assert.Equal((TaskUrgency.DueToday, "Due Today"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, new DateOnly(2026, 12, 6), manilaDec6));
        Assert.Equal((TaskUrgency.Overdue, "Overdue"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, new DateOnly(2026, 12, 6), manilaDec7));

        // Done overrides Overdue even when DueDate is in the past
        Assert.Equal((TaskUrgency.Completed, "Completed"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.Done, new DateOnly(2026, 12, 1), manilaDec7));
        Assert.Equal((TaskUrgency.Completed, "Completed"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.Done, null, manilaDec7));

        // Full non-Done range relative to Dec 7
        Assert.Equal((TaskUrgency.NoDueDate, "No Due Date"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.InProgress, null, manilaDec7));
        Assert.Equal((TaskUrgency.Overdue, "Overdue"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.InProgress, new DateOnly(2026, 12, 6), manilaDec7));
        Assert.Equal((TaskUrgency.DueToday, "Due Today"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.InProgress, new DateOnly(2026, 12, 7), manilaDec7));
        Assert.Equal((TaskUrgency.DueSoon, "Due Soon"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, new DateOnly(2026, 12, 8), manilaDec7));
        Assert.Equal((TaskUrgency.DueSoon, "Due Soon"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, new DateOnly(2026, 12, 10), manilaDec7));
        Assert.Equal((TaskUrgency.Upcoming, "Upcoming"), TaskItemValidator.ComputeUrgency(WorkTaskStatus.ToDo, new DateOnly(2026, 12, 11), manilaDec7));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, "Not Started")]
    [InlineData(3, 0, 0, 0, "Not Started")]
    [InlineData(2, 0, 1, 0, "In Progress")]
    [InlineData(4, 1, 0, 25, "In Progress")]
    [InlineData(8, 1, 0, 13, "In Progress")]
    [InlineData(3, 2, 1, 67, "In Progress")]
    [InlineData(4, 4, 0, 100, "Completed")]
    public void ProgressComputesHalfAwayFromZeroPercentAndDerivedStatus(
        int total,
        int done,
        int inProgress,
        int expectedPercent,
        string expectedStatus)
    {
        var progress = TaskItemValidator.ComputeProgress(total, done, inProgress);

        Assert.Equal(total, progress.TotalCount);
        Assert.Equal(done, progress.DoneCount);
        Assert.Equal(expectedPercent, progress.PercentComplete);
        Assert.Equal(expectedStatus, progress.DerivedStatus);
    }

    [Fact]
    public void PickerRulesBlockPastDatesOnCreateAndPreserveExistingOverdueDateOnEdit()
    {
        var manilaToday = new DateOnly(2026, 12, 7);
        var existingOverdue = new DateOnly(2026, 12, 3);

        Assert.False(TaskItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 6), manilaToday, null));
        Assert.True(TaskItemValidator.IsDueDateAllowedForPicker(manilaToday, manilaToday, null));
        Assert.True(TaskItemValidator.IsDueDateAllowedForPicker(existingOverdue, manilaToday, existingOverdue));
        Assert.False(TaskItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 4), manilaToday, existingOverdue));

        Assert.True(TaskItemValidator.TryParsePickerDueDate("2026-12-03", manilaToday, existingOverdue, out var kept, out var keptError));
        Assert.Equal(existingOverdue, kept);
        Assert.Null(keptError);

        Assert.False(TaskItemValidator.TryParsePickerDueDate("2020-01-01", manilaToday, existingOverdue, out _, out var pastError));
        Assert.Contains("cannot be in the past", pastError);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
