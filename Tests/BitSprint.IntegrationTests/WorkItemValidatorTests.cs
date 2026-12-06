using BitSprint.Models;
using BitSprint.Services;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class WorkItemValidatorTests
{
    [Fact]
    public void ValidProjectAndAssignmentTrimWhitespaceAndPreserveDateOnly()
    {
        var dueDate = new DateOnly(2026, 12, 11);
        var result = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(
            "  CSIT321 Final Project  ",
            WorkItemType.Project,
            "  Build BitSprint MVP  ",
            dueDate));

        Assert.True(result.IsValid);
        Assert.NotNull(result.Normalized);
        Assert.Equal("CSIT321 Final Project", result.Normalized!.Title);
        Assert.Equal(WorkItemType.Project, result.Normalized.Type);
        Assert.Equal("Build BitSprint MVP", result.Normalized.Description);
        Assert.Equal(dueDate, result.Normalized.DueDate);
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    public void BlankOrWhitespaceDescriptionNormalizesToNull(string? description)
    {
        var result = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(
            "Lab Assignment 1",
            WorkItemType.Assignment,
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
        var result = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(
            title,
            WorkItemType.Project,
            null,
            null));

        Assert.False(result.IsValid);
        Assert.Null(result.Normalized);
        Assert.True(result.Errors.ContainsKey(nameof(WorkItem.Title)));
    }

    [Fact]
    public void TitleBoundaryAllowsExact100TrimmedAndRejects101()
    {
        var exact100 = "  " + new string('A', 100) + "  ";
        var ok = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(exact100, WorkItemType.Project, null, null));
        Assert.True(ok.IsValid);
        Assert.Equal(100, ok.Normalized!.Title.Length);

        var over100 = new string('B', 101);
        var fail = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(over100, WorkItemType.Project, null, null));
        Assert.False(fail.IsValid);
        Assert.True(fail.Errors.ContainsKey(nameof(WorkItem.Title)));
    }

    [Fact]
    public void DescriptionBoundaryAllowsExact1000TrimmedAndRejects1001()
    {
        var exact1000 = "  " + new string('D', 1000) + "  ";
        var ok = WorkItemValidator.ValidateAndNormalize(new WorkItemInput("Valid", WorkItemType.Assignment, exact1000, null));
        Assert.True(ok.IsValid);
        Assert.Equal(1000, ok.Normalized!.Description!.Length);

        var over1000 = new string('E', 1001);
        var fail = WorkItemValidator.ValidateAndNormalize(new WorkItemInput("Valid", WorkItemType.Assignment, over1000, null));
        Assert.False(fail.IsValid);
        Assert.True(fail.Errors.ContainsKey(nameof(WorkItem.Description)));
    }

    [Fact]
    public void InvalidWorkItemTypeEnumValueIsRejected()
    {
        var result = WorkItemValidator.ValidateAndNormalize(new WorkItemInput(
            "Valid Title",
            (WorkItemType)999,
            null,
            null));

        Assert.False(result.IsValid);
        Assert.True(result.Errors.ContainsKey(nameof(WorkItem.Type)));
    }

    [Fact]
    public void ManilaTodayRespectsUtcPlusEightBoundaryAndPickerAllowsFutureOrExistingPastDateOnly()
    {
        // 2026-12-06 16:30 UTC is 2026-12-07 00:30 Asia/Manila
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 6, 16, 30, 0, TimeSpan.Zero));
        var manilaToday = WorkItemValidator.GetManilaToday(clock);
        Assert.Equal(new DateOnly(2026, 12, 7), manilaToday);

        // Create mode (existingDueDate = null): past blocked, today & future allowed
        Assert.False(WorkItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 6), manilaToday, null));
        Assert.True(WorkItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 7), manilaToday, null));
        Assert.True(WorkItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 11), manilaToday, null));

        // Edit mode with already-overdue item (2026-12-03): keeping 2026-12-03 is allowed, picking another past date is blocked
        var existingOverdue = new DateOnly(2026, 12, 3);
        Assert.True(WorkItemValidator.IsDueDateAllowedForPicker(existingOverdue, manilaToday, existingOverdue));
        Assert.False(WorkItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 5), manilaToday, existingOverdue));
        Assert.True(WorkItemValidator.IsDueDateAllowedForPicker(new DateOnly(2026, 12, 7), manilaToday, existingOverdue));

        // Text-input parsing for editable date picker
        Assert.True(WorkItemValidator.TryParsePickerDueDate(null, manilaToday, null, out var emptyDate, out var emptyErr));
        Assert.Null(emptyDate);
        Assert.Null(emptyErr);

        Assert.False(WorkItemValidator.TryParsePickerDueDate("not-a-date", manilaToday, null, out _, out var badFormatErr));
        Assert.Contains("yyyy-MM-dd", badFormatErr);

        Assert.False(WorkItemValidator.TryParsePickerDueDate("2020-01-01", manilaToday, null, out _, out var pastErr));
        Assert.Contains("cannot be in the past", pastErr);

        Assert.True(WorkItemValidator.TryParsePickerDueDate("2026-12-11", manilaToday, null, out var futureDate, out var futureErr));
        Assert.Equal(new DateOnly(2026, 12, 11), futureDate);
        Assert.Null(futureErr);

        Assert.True(WorkItemValidator.TryParsePickerDueDate("2026-12-03", manilaToday, existingOverdue, out var keptOverdue, out var keptErr));
        Assert.Equal(existingOverdue, keptOverdue);
        Assert.Null(keptErr);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
