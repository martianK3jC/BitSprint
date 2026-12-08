namespace BitSprint.Services;

public enum MilestoneState
{
    Upcoming = 0,
    Overdue = 1,
    Completed = 2,
}

public sealed record MilestoneInput(
    string? Title,
    DateOnly? TargetDate,
    TimeOnly? TargetTime = null);

public sealed record MilestoneSummary(
    Guid Id,
    Guid WorkItemId,
    string Title,
    DateOnly TargetDate,
    bool IsCompleted,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset CreatedAtUtc,
    MilestoneState State,
    string StateLabel,
    TimeOnly? TargetTime = null);

public sealed record MilestoneCounts(
    int TotalCount,
    int CompletedCount);

public sealed record MilestoneListSnapshot(
    Guid WorkItemId,
    MilestoneCounts Counts,
    IReadOnlyList<MilestoneSummary> Milestones);

public enum MilestoneOperationStatus
{
    Success = 0,
    ValidationFailed = 1,
    NotFound = 2,
    Unauthorized = 3,
    StorageUnavailable = 4,
}

public sealed record MilestoneOperationResult<T>(
    MilestoneOperationStatus Status,
    T? Value,
    IReadOnlyDictionary<string, string>? ValidationErrors = null,
    string? ErrorMessage = null)
{
    public bool Succeeded => Status == MilestoneOperationStatus.Success;

    public static MilestoneOperationResult<T> Ok(T value) =>
        new(MilestoneOperationStatus.Success, value);

    public static MilestoneOperationResult<T> Invalid(IReadOnlyDictionary<string, string> errors, string? message = null) =>
        new(MilestoneOperationStatus.ValidationFailed, default, errors, message ?? "Please review the highlighted fields.");

    public static MilestoneOperationResult<T> Missing() =>
        new(MilestoneOperationStatus.NotFound, default, ErrorMessage: "Milestone or project not found.");

    public static MilestoneOperationResult<T> Denied() =>
        new(MilestoneOperationStatus.Unauthorized, default, ErrorMessage: "Sign in to access your workspace.");

    public static MilestoneOperationResult<T> Unavailable(string message = "BitSprint could not reach the database right now. Your saved milestones were not changed; please try again.") =>
        new(MilestoneOperationStatus.StorageUnavailable, default, ErrorMessage: message);
}
