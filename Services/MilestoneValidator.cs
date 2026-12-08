using System.Globalization;
using BitSprint.Models;

namespace BitSprint.Services;

public sealed record ValidatedMilestoneInput(
    string Title,
    DateOnly TargetDate,
    TimeOnly? TargetTime);

public sealed record MilestoneValidationResult(
    bool IsValid,
    ValidatedMilestoneInput? Normalized,
    IReadOnlyDictionary<string, string> Errors);

public static class MilestoneValidator
{
    public const int MaxTitleLength = 100;

    public static DateOnly GetManilaToday(TimeProvider timeProvider) =>
        WorkItemValidator.GetManilaToday(timeProvider);

    public static bool IsTargetDateAllowedForPicker(
        DateOnly candidate,
        DateOnly manilaToday,
        DateOnly? existingTargetDate) =>
        WorkItemValidator.IsDueDateAllowedForPicker(candidate, manilaToday, existingTargetDate);

    public static MilestoneValidationResult ValidateAndNormalize(MilestoneInput? input)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            errors[nameof(Milestone.Title)] = "Milestone title is required.";
            errors[nameof(Milestone.TargetDate)] = "Target date is required.";
            return new MilestoneValidationResult(false, null, errors);
        }

        var trimmedTitle = input.Title?.Trim() ?? string.Empty;
        if (trimmedTitle.Length == 0)
        {
            errors[nameof(Milestone.Title)] = "Milestone title is required.";
        }
        else if (trimmedTitle.Length > MaxTitleLength)
        {
            errors[nameof(Milestone.Title)] = $"Milestone title must be {MaxTitleLength} characters or fewer.";
        }

        if (!input.TargetDate.HasValue)
        {
            errors[nameof(Milestone.TargetDate)] = "Target date is required.";
        }

        if (input.TargetTime.HasValue && !input.TargetDate.HasValue)
        {
            errors[nameof(Milestone.TargetTime)] = "Choose a date before setting a time.";
        }
        else if (input.TargetTime is { } selectedTime && selectedTime.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            errors[nameof(Milestone.TargetTime)] = "Choose hours and minutes only.";
        }

        if (errors.Count > 0)
        {
            return new MilestoneValidationResult(false, null, errors);
        }

        return new MilestoneValidationResult(
            true,
            new ValidatedMilestoneInput(trimmedTitle, input.TargetDate!.Value, input.TargetTime),
            errors);
    }

    public static (MilestoneState State, string Label) ComputeState(
        bool isCompleted,
        DateOnly targetDate,
        DateOnly manilaToday)
    {
        if (isCompleted)
        {
            return (MilestoneState.Completed, "Completed");
        }

        if (targetDate < manilaToday)
        {
            return (MilestoneState.Overdue, "Overdue");
        }

        return (MilestoneState.Upcoming, string.Empty);
    }

    public static (MilestoneState State, string Label) ComputeState(
        bool isCompleted, DateOnly targetDate, TimeOnly? targetTime, DateTime manilaNow)
    {
        var today = DateOnly.FromDateTime(manilaNow);
        if (!isCompleted && targetDate == today && targetTime.HasValue
            && TimeOnly.FromDateTime(manilaNow) > targetTime.Value)
        {
            return (MilestoneState.Overdue, "Overdue");
        }
        return ComputeState(isCompleted, targetDate, today);
    }

    public static bool TryParsePickerTargetDate(
        string? text,
        DateOnly manilaToday,
        DateOnly? existingTargetDate,
        out DateOnly? parsedDate,
        out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            parsedDate = null;
            errorMessage = "Target date is required.";
            return false;
        }

        if (!DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var candidate))
        {
            parsedDate = null;
            errorMessage = "Enter a valid target date in yyyy-MM-dd format.";
            return false;
        }

        if (!IsTargetDateAllowedForPicker(candidate, manilaToday, existingTargetDate))
        {
            parsedDate = null;
            errorMessage = "Target date cannot be in the past.";
            return false;
        }

        parsedDate = candidate;
        errorMessage = null;
        return true;
    }
}
