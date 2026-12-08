using BitSprint.Models;

namespace BitSprint.Services;

public sealed record WorkItemInput(
    string? Title,
    WorkItemType Type,
    string? Description,
    DateOnly? DueDate,
    TimeOnly? DueTime = null);

public sealed record WorkItemSummary(
    Guid Id,
    string Title,
    WorkItemType Type,
    string? Description,
    DateOnly? DueDate,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    ProjectTaskProgress? TaskProgress = null,
    MilestoneCounts? MilestoneCounts = null,
    TimeOnly? DueTime = null);

public enum WorkItemOperationStatus
{
    Success = 0,
    ValidationFailed = 1,
    NotFound = 2,
    Unauthorized = 3,
    StorageUnavailable = 4,
}

public sealed record WorkItemResult<T>(
    WorkItemOperationStatus Status,
    T? Value,
    IReadOnlyDictionary<string, string>? ValidationErrors = null,
    string? ErrorMessage = null)
{
    public bool Succeeded => Status == WorkItemOperationStatus.Success;

    public static WorkItemResult<T> Ok(T value) =>
        new(WorkItemOperationStatus.Success, value);

    public static WorkItemResult<T> Invalid(IReadOnlyDictionary<string, string> errors, string? message = null) =>
        new(WorkItemOperationStatus.ValidationFailed, default, errors, message ?? "Please review the highlighted fields.");

    public static WorkItemResult<T> Missing() =>
        new(WorkItemOperationStatus.NotFound, default, ErrorMessage: "Work item not found.");

    public static WorkItemResult<T> Denied() =>
        new(WorkItemOperationStatus.Unauthorized, default, ErrorMessage: "Sign in to access your workspace.");

    public static WorkItemResult<T> Unavailable(string message = "BitSprint could not reach the database right now. Your saved work was not changed; please try again.") =>
        new(WorkItemOperationStatus.StorageUnavailable, default, ErrorMessage: message);
}
