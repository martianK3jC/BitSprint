using BitSprint.Models;

namespace BitSprint.Services;

public sealed record ValidatedTaskItemInput(
    string Title,
    WorkTaskStatus Status,
    WorkTaskPriority Priority,
    string? Description,
    DateOnly? DueDate,
    TimeOnly? DueTime);

public sealed record TaskItemValidationResult(
    bool IsValid,
    ValidatedTaskItemInput? Normalized,
    IReadOnlyDictionary<string, string> Errors);

public static class TaskItemValidator
{
    public const int MaxTitleLength = 120;
    public const int MaxDescriptionLength = 1000;

    public const string DerivedNotStarted = "Not Started";
    public const string DerivedInProgress = "In Progress";
    public const string DerivedCompleted = "Completed";

    public static DateOnly GetManilaToday(TimeProvider timeProvider) =>
        WorkItemValidator.GetManilaToday(timeProvider);

    public static bool IsDueDateAllowedForPicker(DateOnly candidate, DateOnly manilaToday, DateOnly? existingDueDate) =>
        WorkItemValidator.IsDueDateAllowedForPicker(candidate, manilaToday, existingDueDate);

    public static bool TryParsePickerDueDate(
        string? text,
        DateOnly manilaToday,
        DateOnly? existingDueDate,
        out DateOnly? parsedDate,
        out string? errorMessage) =>
        WorkItemValidator.TryParsePickerDueDate(text, manilaToday, existingDueDate, out parsedDate, out errorMessage);

    public static TaskItemValidationResult ValidateAndNormalize(TaskItemInput? input)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            errors[nameof(TaskItem.Title)] = "Task title is required.";
            return new TaskItemValidationResult(false, null, errors);
        }

        var trimmedTitle = input.Title?.Trim() ?? string.Empty;
        if (trimmedTitle.Length == 0)
        {
            errors[nameof(TaskItem.Title)] = "Task title is required.";
        }
        else if (trimmedTitle.Length > MaxTitleLength)
        {
            errors[nameof(TaskItem.Title)] = $"Task title must be {MaxTitleLength} characters or fewer.";
        }

        if (!Enum.IsDefined(input.Status))
        {
            errors[nameof(TaskItem.Status)] = "Choose To Do, In Progress, or Done.";
        }

        if (!Enum.IsDefined(input.Priority))
        {
            errors[nameof(TaskItem.Priority)] = "Choose Low, Medium, or High priority.";
        }

        string? normalizedDescription = null;
        if (input.Description is not null)
        {
            var trimmedDescription = input.Description.Trim();
            if (trimmedDescription.Length > MaxDescriptionLength)
            {
                errors[nameof(TaskItem.Description)] = $"Description must be {MaxDescriptionLength:N0} characters or fewer.";
            }
            else if (trimmedDescription.Length > 0)
            {
                normalizedDescription = trimmedDescription;
            }
        }

        if (input.DueTime.HasValue && !input.DueDate.HasValue)
        {
            errors[nameof(TaskItem.DueTime)] = "Choose a date before setting a time.";
        }
        else if (input.DueTime is { } selectedTime && selectedTime.Ticks % TimeSpan.TicksPerMinute != 0)
        {
            errors[nameof(TaskItem.DueTime)] = "Choose hours and minutes only.";
        }

        if (errors.Count > 0)
        {
            return new TaskItemValidationResult(false, null, errors);
        }

        return new TaskItemValidationResult(
            true,
            new ValidatedTaskItemInput(trimmedTitle, input.Status, input.Priority, normalizedDescription, input.DueDate, input.DueTime),
            errors);
    }

    public static (TaskUrgency Urgency, string Label) ComputeUrgency(
        WorkTaskStatus status,
        DateOnly? dueDate,
        DateOnly manilaToday)
    {
        if (status == WorkTaskStatus.Done)
        {
            return (TaskUrgency.Completed, "Completed");
        }

        if (!dueDate.HasValue)
        {
            return (TaskUrgency.NoDueDate, "No Due Date");
        }

        var value = dueDate.Value;
        if (value < manilaToday)
        {
            return (TaskUrgency.Overdue, "Overdue");
        }

        if (value == manilaToday)
        {
            return (TaskUrgency.DueToday, "Due Today");
        }

        if (value <= manilaToday.AddDays(3))
        {
            return (TaskUrgency.DueSoon, "Due Soon");
        }

        return (TaskUrgency.Upcoming, "Upcoming");
    }

    public static (TaskUrgency Urgency, string Label) ComputeUrgency(
        WorkTaskStatus status, DateOnly? dueDate, TimeOnly? dueTime, DateTime manilaNow)
    {
        var result = ComputeUrgency(status, dueDate, DateOnly.FromDateTime(manilaNow));
        if (result.Urgency == TaskUrgency.DueToday && dueTime.HasValue
            && TimeOnly.FromDateTime(manilaNow) > dueTime.Value)
        {
            return (TaskUrgency.Overdue, "Overdue");
        }
        return result;
    }

    public static ProjectTaskProgress ComputeProgress(int totalCount, int doneCount, int inProgressCount)
    {
        if (totalCount <= 0)
        {
            return new ProjectTaskProgress(0, 0, 0, DerivedNotStarted);
        }

        var clampedDone = Math.Clamp(doneCount, 0, totalCount);
        var clampedInProgress = Math.Clamp(inProgressCount, 0, totalCount - clampedDone);

        if (clampedDone == totalCount)
        {
            return new ProjectTaskProgress(totalCount, clampedDone, 100, DerivedCompleted);
        }

        if (clampedDone == 0 && clampedInProgress == 0)
        {
            return new ProjectTaskProgress(totalCount, 0, 0, DerivedNotStarted);
        }

        var percent = (int)Math.Round(clampedDone * 100.0 / totalCount, MidpointRounding.AwayFromZero);
        return new ProjectTaskProgress(totalCount, clampedDone, percent, DerivedInProgress);
    }
}
