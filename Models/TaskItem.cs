namespace BitSprint.Models;

public sealed class TaskItem
{
    public Guid Id { get; set; }
    public Guid WorkItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public WorkTaskStatus Status { get; set; } = WorkTaskStatus.ToDo;
    public WorkTaskPriority Priority { get; set; } = WorkTaskPriority.Medium;
    public string? Description { get; set; }
    public DateOnly? DueDate { get; set; }
    public TimeOnly? DueTime { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public WorkItem WorkItem { get; set; } = null!;
}
