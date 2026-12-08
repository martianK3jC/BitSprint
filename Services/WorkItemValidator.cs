using System.Globalization;
using BitSprint.Models;

namespace BitSprint.Services;

public sealed record ValidatedWorkItemInput(
    string Title,
    WorkItemType Type,
    string? Description,
    DateOnly? DueDate,
    TimeOnly? DueTime);

public sealed record WorkItemValidationResult(
    bool IsValid,
    ValidatedWorkItemInput? Normalized,
    IReadOnlyDictionary<string, string> Errors);

public static class WorkItemValidator
{
    public const int MaxTitleLength = 100;
    public const int MaxDescriptionLength = 1000;
    private static readonly TimeZoneInfo ManilaTimeZone = ResolveManilaTimeZone();

    public static DateTime GetManilaNow(TimeProvider timeProvider) =>
        TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), ManilaTimeZone).DateTime;

    public static DateOnly GetManilaToday(TimeProvider timeProvider) =>
        DateOnly.FromDateTime(GetManilaNow(timeProvider));

    public static bool IsDueDateAllowedForPicker(DateOnly candidate, DateOnly manilaToday, DateOnly? existingDueDate) =>
        candidate >= manilaToday || (existingDueDate.HasValue && candidate == existingDueDate.Value);

    public static bool TryParsePickerDueDate(
        string? text,
        DateOnly manilaToday,
        DateOnly? existingDueDate,
        out DateOnly? parsedDate,
        out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            parsedDate = null;
            errorMessage = null;
            return true;
        }

        if (!DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var candidate))
        {
            parsedDate = null;
            errorMessage = "Enter a valid due date in yyyy-MM-dd format or leave it blank.";
            return false;
        }

        if (!IsDueDateAllowedForPicker(candidate, manilaToday, existingDueDate))
        {
            parsedDate = null;
            errorMessage = "Due date cannot be in the past.";
            return false;
        }

        parsedDate = candidate;
        errorMessage = null;
        return true;
    }

    private static TimeZoneInfo ResolveManilaTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Singapore Standard Time");
        }
    }

    public static WorkItemValidationResult ValidateAndNormalize(WorkItemInput? input)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            errors[nameof(WorkItem.Title)] = "Title is required.";
            return new WorkItemValidationResult(false, null, errors);
        }

        var trimmedTitle = input.Title?.Trim() ?? string.Empty;
        if (trimmedTitle.Length == 0)
        {
            errors[nameof(WorkItem.Title)] = "Title is required.";
        }
        else if (trimmedTitle.Length > MaxTitleLength)
        {
            errors[nameof(WorkItem.Title)] = $"Title must be {MaxTitleLength} characters or fewer.";
        }

        if (!Enum.IsDefined(input.Type))
        {
            errors[nameof(WorkItem.Type)] = "Choose either Project or Assignment.";
        }

        string? normalizedDescription = null;
        if (input.Description is not null)
        {
            var trimmedDescription = input.Description.Trim();
            if (trimmedDescription.Length > MaxDescriptionLength)
            {
                errors[nameof(WorkItem.Description)] = $"Description must be {MaxDescriptionLength:N0} characters or fewer.";
            }
            else if (trimmedDescription.Length > 0)
            {
                normalizedDescription = trimmedDescription;
            }
        }

        if (input.DueTime.HasValue && !input.DueDate.HasValue)
        {
            errors[nameof(WorkItem.DueTime)] = "Choose a date before setting a time.";
        }
        else if (input.DueTime is { } selectedTime && selectedTime.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            errors[nameof(WorkItem.DueTime)] = "Choose hours and minutes only.";
        }

        if (errors.Count > 0)
        {
            return new WorkItemValidationResult(false, null, errors);
        }

        return new WorkItemValidationResult(
            true,
            new ValidatedWorkItemInput(trimmedTitle, input.Type, normalizedDescription, input.DueDate, input.DueTime),
            errors);
    }
}
