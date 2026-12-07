using BitSprint.Models;
using BitSprint.Services;
using Xunit;

namespace BitSprint.IntegrationTests;

public sealed class MilestoneValidatorTests
{
    [Fact]
    public void ValidateAndNormalizeEnforcesTrimmedTitle1To100AndRequiredTargetDate()
    {
        var nullResult = MilestoneValidator.ValidateAndNormalize(null);
        Assert.False(nullResult.IsValid);
        Assert.Null(nullResult.Normalized);
        Assert.Equal("Milestone title is required.", nullResult.Errors[nameof(Milestone.Title)]);
        Assert.Equal("Target date is required.", nullResult.Errors[nameof(Milestone.TargetDate)]);

        foreach (var blank in new[] { null, "", "   \t\r\n  " })
        {
            var blankResult = MilestoneValidator.ValidateAndNormalize(new MilestoneInput(blank, new DateOnly(2026, 12, 10)));
            Assert.False(blankResult.IsValid);
            Assert.Null(blankResult.Normalized);
            Assert.Equal("Milestone title is required.", blankResult.Errors[nameof(Milestone.Title)]);
        }

        var missingDate = MilestoneValidator.ValidateAndNormalize(new MilestoneInput("Prototype freeze", null));
        Assert.False(missingDate.IsValid);
        Assert.Null(missingDate.Normalized);
        Assert.Equal("Target date is required.", missingDate.Errors[nameof(Milestone.TargetDate)]);

        var exact100 = "  " + new string('M', 100) + "  ";
        var ok100 = MilestoneValidator.ValidateAndNormalize(new MilestoneInput(exact100, new DateOnly(2026, 12, 11)));
        Assert.True(ok100.IsValid);
        Assert.NotNull(ok100.Normalized);
        Assert.Equal(100, ok100.Normalized!.Title.Length);
        Assert.Equal(new string('M', 100), ok100.Normalized.Title);
        Assert.Equal(new DateOnly(2026, 12, 11), ok100.Normalized.TargetDate);
        Assert.Empty(ok100.Errors);

        var over100 = new string('X', 101);
        var fail101 = MilestoneValidator.ValidateAndNormalize(new MilestoneInput(over100, new DateOnly(2026, 12, 11)));
        Assert.False(fail101.IsValid);
        Assert.Null(fail101.Normalized);
        Assert.Equal("Milestone title must be 100 characters or fewer.", fail101.Errors[nameof(Milestone.Title)]);

        // Server accepts past target dates so overdue fixtures and unchanged past edits work.
        var pastDate = new DateOnly(2025, 1, 15);
        var okPast = MilestoneValidator.ValidateAndNormalize(new MilestoneInput("  Past Checkpoint  ", pastDate));
        Assert.True(okPast.IsValid);
        Assert.Equal("Past Checkpoint", okPast.Normalized!.Title);
        Assert.Equal(pastDate, okPast.Normalized.TargetDate);
    }

    [Fact]
    public void ComputeStateUsesManilaMidnightAndCompletedNeverOverdue()
    {
        // 2026-12-06 15:59:59 UTC == 2026-12-06 23:59:59 Asia/Manila
        var clock = new TestClock(new DateTimeOffset(2026, 12, 6, 15, 59, 59, TimeSpan.Zero));
        var manilaDec6 = MilestoneValidator.GetManilaToday(clock);
        Assert.Equal(new DateOnly(2026, 12, 6), manilaDec6);

        // On Dec 6 Manila, a Dec 6 target is not overdue.
        var onTarget = MilestoneValidator.ComputeState(isCompleted: false, new DateOnly(2026, 12, 6), manilaDec6);
        Assert.Equal((MilestoneState.Upcoming, string.Empty), onTarget);

        // One second later: 2026-12-06 16:00:00 UTC == 2026-12-07 00:00:00 Asia/Manila
        clock.Advance(TimeSpan.FromSeconds(1));
        var manilaDec7 = MilestoneValidator.GetManilaToday(clock);
        Assert.Equal(new DateOnly(2026, 12, 7), manilaDec7);

        // Now Dec 6 is yesterday => Overdue while incomplete.
        Assert.Equal(
            (MilestoneState.Overdue, "Overdue"),
            MilestoneValidator.ComputeState(isCompleted: false, new DateOnly(2026, 12, 6), manilaDec7));

        // Today and future while incomplete => Upcoming (no overdue warning).
        Assert.Equal(
            (MilestoneState.Upcoming, string.Empty),
            MilestoneValidator.ComputeState(isCompleted: false, new DateOnly(2026, 12, 7), manilaDec7));
        Assert.Equal(
            (MilestoneState.Upcoming, string.Empty),
            MilestoneValidator.ComputeState(isCompleted: false, new DateOnly(2026, 12, 12), manilaDec7));

        // Completed never shows Overdue, even when TargetDate is in the past.
        Assert.Equal(
            (MilestoneState.Completed, "Completed"),
            MilestoneValidator.ComputeState(isCompleted: true, new DateOnly(2026, 12, 1), manilaDec7));
        Assert.Equal(
            (MilestoneState.Completed, "Completed"),
            MilestoneValidator.ComputeState(isCompleted: true, new DateOnly(2026, 12, 12), manilaDec7));
    }

    [Fact]
    public void PickerRejectsPastAndBlankOnCreateAndPreservesExistingPastDateOnEdit()
    {
        var manilaToday = new DateOnly(2026, 12, 7);
        var existingOverdue = new DateOnly(2026, 12, 3);

        // Blank and invalid text are rejected (TargetDate is required).
        Assert.False(MilestoneValidator.TryParsePickerTargetDate(null, manilaToday, null, out var parsedNull, out var nullErr));
        Assert.Null(parsedNull);
        Assert.Equal("Target date is required.", nullErr);

        Assert.False(MilestoneValidator.TryParsePickerTargetDate("   ", manilaToday, existingOverdue, out _, out var blankErr));
        Assert.Equal("Target date is required.", blankErr);

        Assert.False(MilestoneValidator.TryParsePickerTargetDate("not-a-date", manilaToday, null, out _, out var badErr));
        Assert.NotNull(badErr);
        Assert.Contains("yyyy-MM-dd", badErr);

        // Create blocks past dates, allows today and future.
        Assert.False(MilestoneValidator.TryParsePickerTargetDate("2026-12-06", manilaToday, null, out _, out var pastCreateErr));
        Assert.Equal("Target date cannot be in the past.", pastCreateErr);

        Assert.True(MilestoneValidator.TryParsePickerTargetDate("2026-12-07", manilaToday, null, out var todayParsed, out var todayErr));
        Assert.Equal(manilaToday, todayParsed);
        Assert.Null(todayErr);

        Assert.True(MilestoneValidator.TryParsePickerTargetDate("2026-12-11", manilaToday, null, out var futureParsed, out var futureErr));
        Assert.Equal(new DateOnly(2026, 12, 11), futureParsed);
        Assert.Null(futureErr);

        // Edit preserves unchanged existing past date, rejects a different past date, allows today/future.
        Assert.True(MilestoneValidator.TryParsePickerTargetDate("2026-12-03", manilaToday, existingOverdue, out var kept, out var keptErr));
        Assert.Equal(existingOverdue, kept);
        Assert.Null(keptErr);

        Assert.False(MilestoneValidator.TryParsePickerTargetDate("2026-12-04", manilaToday, existingOverdue, out _, out var otherPastErr));
        Assert.Equal("Target date cannot be in the past.", otherPastErr);

        Assert.True(MilestoneValidator.TryParsePickerTargetDate("2026-12-08", manilaToday, existingOverdue, out var movedForward, out var forwardErr));
        Assert.Equal(new DateOnly(2026, 12, 8), movedForward);
        Assert.Null(forwardErr);
    }
}
