using BitSprint.Models;

namespace BitSprint.Services;

public enum TaskUrgency
{
    NoDueDate = 0,
    Upcoming = 1,
    DueSoon = 2,
    DueToday = 3,
    Overdue = 4,
    Completed = 5,
}

public sealed record TaskItemInput(
    string? Title,
    WorkTaskStatus Status = WorkTaskStatus.ToDo,
    WorkTaskPriority Priority = WorkTaskPriority.Medium,
    string? Description = null,
    DateOnly? DueDate = null,
    TimeOnly? DueTime = null);

public sealed record TaskItemSummary(
    Guid Id,
    Guid WorkItemId,
    string Title,
    WorkTaskStatus Status,
    WorkTaskPriority Priority,
    string? Description,
    DateOnly? DueDate,
    TaskUrgency Urgency,
    string UrgencyLabel,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    TimeOnly? DueTime = null);

public sealed record TaskBoardFilter(
    WorkTaskStatus? Status = null,
    WorkTaskPriority? Priority = null,
    bool SortByDueDate = false);

public sealed record ProjectTaskProgress(
    int TotalCount,
    int DoneCount,
    int PercentComplete,
    string DerivedStatus);

public sealed record TaskBoardSnapshot(
    Guid WorkItemId,
    ProjectTaskProgress Progress,
    IReadOnlyList<TaskItemSummary> Tasks);

public enum TaskItemOperationStatus
{
    Success = 0,
    ValidationFailed = 1,
    NotFound = 2,
    Unauthorized = 3,
    StorageUnavailable = 4,
}

public sealed record TaskItemOperationResult<T>(
    TaskItemOperationStatus Status,
    T? Value,
    IReadOnlyDictionary<string, string>? ValidationErrors = null,
    string? ErrorMessage = null)
{
    public bool Succeeded => Status == TaskItemOperationStatus.Success;

    public static TaskItemOperationResult<T> Ok(T value) =>
        new(TaskItemOperationStatus.Success, value);

    public static TaskItemOperationResult<T> Invalid(IReadOnlyDictionary<string, string> errors, string? message = null) =>
        new(TaskItemOperationStatus.ValidationFailed, default, errors, message ?? "Please review the highlighted fields.");

    public static TaskItemOperationResult<T> Missing() =>
        new(TaskItemOperationStatus.NotFound, default, ErrorMessage: "Task or project not found.");

    public static TaskItemOperationResult<T> Denied() =>
        new(TaskItemOperationStatus.Unauthorized, default, ErrorMessage: "Sign in to access your workspace.");

    public static TaskItemOperationResult<T> Unavailable(string message = "BitSprint could not reach the database right now. Your saved tasks were not changed; please try again.") =>
        new(TaskItemOperationStatus.StorageUnavailable, default, ErrorMessage: message);
}
