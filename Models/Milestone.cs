namespace BitSprint.Models;

public sealed class Milestone
{
    public Guid Id { get; set; }
    public Guid WorkItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateOnly TargetDate { get; set; }
    public TimeOnly? TargetTime { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public WorkItem WorkItem { get; set; } = null!;
}
