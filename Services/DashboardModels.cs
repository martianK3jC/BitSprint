namespace BitSprint.Services;

public sealed record DashboardTaskProgress(int TotalCount, int DoneCount, int Percent);

public sealed record DashboardDeadline(
    Guid TaskId,
    string TaskTitle,
    Guid ProjectId,
    string ProjectTitle,
    DateOnly DueDate,
    string UrgencyLabel,
    TimeOnly? DueTime = null);

public sealed record DashboardSummary(
    int ProjectCount,
    int AssignmentCount,
    DashboardTaskProgress TaskProgress,
    MilestoneCounts Milestones,
    IReadOnlyList<DashboardDeadline> Overdue,
    IReadOnlyList<DashboardDeadline> DueTodayAndLater);

public enum DashboardReadStatus
{
    Denied,
    Success,
    Unavailable,
}

public sealed record DashboardReadResult(DashboardReadStatus Status, DashboardSummary? Summary = null);
