namespace BitSprint.Models;

public sealed class WorkItem
{
    public Guid Id { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public WorkItemType Type { get; set; } = WorkItemType.Project;
    public string? Description { get; set; }
    public DateOnly? DueDate { get; set; }
    public TimeOnly? DueTime { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public ICollection<TaskItem> TaskItems { get; } = new List<TaskItem>();
    public ICollection<Milestone> Milestones { get; } = new List<Milestone>();
}
