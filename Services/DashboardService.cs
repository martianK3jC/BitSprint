using System.Data.Common;
using BitSprint.Data;
using BitSprint.Models;
using Microsoft.EntityFrameworkCore;

namespace BitSprint.Services;

public sealed class DashboardService(
    IDbContextFactory<PostgresIdentityDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<DashboardService> logger)
{
    public async Task<DashboardReadResult> ReadAsync(string? ownerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return new(DashboardReadStatus.Denied);
        }

        try
        {
            var summary = await LoadSummaryAsync(ownerId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(DashboardReadStatus.Success, summary);
        }
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Dashboard lookup failed due to a storage error ({ExceptionType}).", exception.GetType().Name);
            return new(DashboardReadStatus.Unavailable);
        }
    }

    private async Task<DashboardSummary> LoadSummaryAsync(string ownerId, CancellationToken cancellationToken)
    {
        var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workItems = await db.WorkItems
            .AsNoTracking()
            .Where(item => item.OwnerId == ownerId)
            .GroupBy(item => item.Type)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

        var ownedProjectTasks = db.TaskItems
            .AsNoTracking()
            .Where(task => task.WorkItem.OwnerId == ownerId && task.WorkItem.Type == WorkItemType.Project);
        var taskCounts = await ownedProjectTasks
            .GroupBy(task => task.Status)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

        var milestoneCounts = await db.Milestones
            .AsNoTracking()
            .Where(milestone => milestone.WorkItem.OwnerId == ownerId && milestone.WorkItem.Type == WorkItemType.Project)
            .GroupBy(milestone => milestone.IsCompleted)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

        var deadlines = await ownedProjectTasks
            .Where(task => task.Status != WorkTaskStatus.Done && task.DueDate.HasValue)
            .Select(task => new
            {
                task.Id,
                TaskTitle = task.Title,
                ProjectId = task.WorkItemId,
                ProjectTitle = task.WorkItem.Title,
                DueDate = task.DueDate!.Value,
                task.DueTime,
                task.Status,
                task.Priority,
                task.CreatedAtUtc,
            })
            .ToListAsync(cancellationToken);

        var progress = TaskItemValidator.ComputeProgress(
            taskCounts.Values.Sum(),
            taskCounts.GetValueOrDefault(WorkTaskStatus.Done),
            taskCounts.GetValueOrDefault(WorkTaskStatus.InProgress));
        var overdue = new List<DashboardDeadline>();
        var dueTodayAndLater = new List<DashboardDeadline>();
        foreach (var task in deadlines.OrderBy(task => task.DueDate)
            .ThenBy(task => task.DueTime ?? TimeOnly.MaxValue)
            .ThenByDescending(task => (int)task.Priority)
            .ThenByDescending(task => task.CreatedAtUtc)
            .ThenByDescending(task => task.Id))
        {
            var (urgency, label) = TaskItemValidator.ComputeUrgency(task.Status, task.DueDate, task.DueTime, manilaNow);
            var row = new DashboardDeadline(task.Id, task.TaskTitle, task.ProjectId, task.ProjectTitle, task.DueDate, label, task.DueTime);
            var section = urgency == TaskUrgency.Overdue ? overdue : dueTodayAndLater;
            section.Add(row);
        }

        return new DashboardSummary(
            workItems.GetValueOrDefault(WorkItemType.Project),
            workItems.GetValueOrDefault(WorkItemType.Assignment),
            new(progress.TotalCount, progress.DoneCount, progress.PercentComplete),
            new(milestoneCounts.Values.Sum(), milestoneCounts.GetValueOrDefault(true)),
            overdue,
            dueTodayAndLater);
    }
}
