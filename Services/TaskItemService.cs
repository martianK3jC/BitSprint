using System.Data;
using BitSprint.Data;
using BitSprint.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Services;

public sealed class TaskItemService(
    IDbContextFactory<PostgresIdentityDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<TaskItemService> logger)
{
    public async Task<TaskItemOperationResult<TaskBoardSnapshot>> GetBoardAsync(
        string? ownerId,
        Guid workItemId,
        TaskBoardFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return TaskItemOperationResult<TaskBoardSnapshot>.Denied();
        }

        var effectiveFilter = filter ?? new TaskBoardFilter();
        var filterErrors = ValidateFilter(effectiveFilter);
        if (filterErrors is not null)
        {
            return TaskItemOperationResult<TaskBoardSnapshot>.Invalid(filterErrors);
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var projectExists = await db.WorkItems
                .AsNoTracking()
                .AnyAsync(
                    w => w.Id == workItemId && w.OwnerId == ownerId && w.Type == WorkItemType.Project,
                    cancellationToken);

            if (!projectExists)
            {
                return TaskItemOperationResult<TaskBoardSnapshot>.Missing();
            }

            var allEntities = await db.TaskItems
                .AsNoTracking()
                .Where(t => t.WorkItemId == workItemId
                    && t.WorkItem.OwnerId == ownerId
                    && t.WorkItem.Type == WorkItemType.Project)
                .ToListAsync(cancellationToken);

            var doneCount = allEntities.Count(t => t.Status == WorkTaskStatus.Done);
            var inProgressCount = allEntities.Count(t => t.Status == WorkTaskStatus.InProgress);
            var progress = TaskItemValidator.ComputeProgress(allEntities.Count, doneCount, inProgressCount);

            IEnumerable<TaskItem> filtered = allEntities;
            if (effectiveFilter.Status.HasValue)
            {
                var statusFilter = effectiveFilter.Status.Value;
                filtered = filtered.Where(t => t.Status == statusFilter);
            }

            if (effectiveFilter.Priority.HasValue)
            {
                var priorityFilter = effectiveFilter.Priority.Value;
                filtered = filtered.Where(t => t.Priority == priorityFilter);
            }

            var ordered = effectiveFilter.SortByDueDate
                ? filtered
                    .OrderBy(t => t.DueDate is null ? 1 : 0)
                    .ThenBy(t => t.DueDate)
                    .ThenBy(t => t.DueTime ?? TimeOnly.MaxValue)
                    .ThenByDescending(t => (int)t.Priority)
                    .ThenByDescending(t => t.CreatedAtUtc)
                    .ThenByDescending(t => t.Id)
                : filtered
                    .OrderByDescending(t => t.CreatedAtUtc)
                    .ThenByDescending(t => t.Id);

            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            var summaries = ordered
                .Select(t => ToSummary(t, manilaNow))
                .ToList();

            return TaskItemOperationResult<TaskBoardSnapshot>.Ok(
                new TaskBoardSnapshot(workItemId, progress, summaries));
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("TaskItem board lookup failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return TaskItemOperationResult<TaskBoardSnapshot>.Unavailable();
        }
    }

    public async Task<TaskItemOperationResult<TaskItemSummary>> CreateAsync(
        string? ownerId,
        Guid workItemId,
        TaskItemInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return TaskItemOperationResult<TaskItemSummary>.Denied();
        }

        var validation = TaskItemValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return TaskItemOperationResult<TaskItemSummary>.Invalid(validation.Errors);
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var projectExists = await db.WorkItems
                .AsNoTracking()
                .AnyAsync(
                    w => w.Id == workItemId && w.OwnerId == ownerId && w.Type == WorkItemType.Project,
                    cancellationToken);

            if (!projectExists)
            {
                return TaskItemOperationResult<TaskItemSummary>.Missing();
            }

            var normalized = validation.Normalized;
            var now = timeProvider.GetUtcNow();
            var entity = new TaskItem
            {
                Id = Guid.CreateVersion7(),
                WorkItemId = workItemId,
                Title = normalized.Title,
                Status = normalized.Status,
                Priority = normalized.Priority,
                Description = normalized.Description,
                DueDate = normalized.DueDate,
                DueTime = normalized.DueTime,
                CompletedAtUtc = normalized.Status == WorkTaskStatus.Done ? now : null,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };

            db.TaskItems.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            return TaskItemOperationResult<TaskItemSummary>.Ok(ToSummary(entity, manilaNow));
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return TaskItemOperationResult<TaskItemSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("TaskItem create failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return TaskItemOperationResult<TaskItemSummary>.Unavailable();
        }
    }

    public async Task<TaskItemOperationResult<TaskItemSummary>> UpdateAsync(
        string? ownerId,
        Guid workItemId,
        Guid taskId,
        TaskItemInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return TaskItemOperationResult<TaskItemSummary>.Denied();
        }

        var validation = TaskItemValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return TaskItemOperationResult<TaskItemSummary>.Invalid(validation.Errors);
        }

        var normalized = validation.Normalized;
        return await ChangeTaskAsync(
            ownerId, workItemId, taskId,
            (_, entity) =>
            {
                entity.Title = normalized.Title;
                entity.Priority = normalized.Priority;
                entity.Description = normalized.Description;
                entity.DueDate = normalized.DueDate;
                entity.DueTime = normalized.DueTime;
                SetStatus(entity, normalized.Status);
            },
            entity => ToSummary(entity, WorkItemValidator.GetManilaNow(timeProvider)),
            cancellationToken);
    }

    public async Task<TaskItemOperationResult<TaskItemSummary>> MoveStatusAsync(
        string? ownerId,
        Guid workItemId,
        Guid taskId,
        WorkTaskStatus newStatus,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return TaskItemOperationResult<TaskItemSummary>.Denied();
        }

        if (!Enum.IsDefined(newStatus))
        {
            return TaskItemOperationResult<TaskItemSummary>.Invalid(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [nameof(TaskItem.Status)] = "Choose To Do, In Progress, or Done."
                });
        }

        return await ChangeTaskAsync(
            ownerId, workItemId, taskId,
            (_, entity) => SetStatus(entity, newStatus),
            entity => ToSummary(entity, WorkItemValidator.GetManilaNow(timeProvider)),
            cancellationToken);
    }

    public async Task<TaskItemOperationResult<bool>> DeleteAsync(
        string? ownerId,
        Guid workItemId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return TaskItemOperationResult<bool>.Denied();
        }

        return await ChangeTaskAsync(
            ownerId, workItemId, taskId,
            (db, entity) => db.TaskItems.Remove(entity),
            _ => true,
            cancellationToken);
    }

    private async Task<TaskItemOperationResult<T>> ChangeTaskAsync<T>(
        string ownerId,
        Guid workItemId,
        Guid taskId,
        Action<PostgresIdentityDbContext, TaskItem> change,
        Func<TaskItem, T> savedValue,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var ownedTask = db.TaskItems.Where(t => t.Id == taskId
                && t.WorkItemId == workItemId
                && t.WorkItem.OwnerId == ownerId
                && t.WorkItem.Type == WorkItemType.Project);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var entity = await ownedTask.FirstOrDefaultAsync(cancellationToken);
                if (entity is null)
                {
                    return TaskItemOperationResult<T>.Missing();
                }

                change(db, entity);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    return TaskItemOperationResult<T>.Ok(savedValue(entity));
                }
                catch (DbUpdateConcurrencyException exception)
                    when (exception.InnerException is not PostgresException && exception.Entries.Count != 0)
                {
                    // Read the owned row again so status and completion use the current persisted state.
                    db.Entry(entity).State = EntityState.Detached;
                }
            }

            return await ownedTask.AnyAsync(cancellationToken)
                ? TaskItemOperationResult<T>.Unavailable("This task changed while you were saving. Please try again.")
                : TaskItemOperationResult<T>.Missing();
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return TaskItemOperationResult<T>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("TaskItem change failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return TaskItemOperationResult<T>.Unavailable();
        }
    }

    private void SetStatus(TaskItem entity, WorkTaskStatus nextStatus)
    {
        var now = timeProvider.GetUtcNow();
        entity.CompletedAtUtc = nextStatus == WorkTaskStatus.Done
            ? (entity.Status == WorkTaskStatus.Done ? entity.CompletedAtUtc ?? now : now)
            : null;
        entity.Status = nextStatus;
        entity.UpdatedAtUtc = now;
    }

    private static Dictionary<string, string>? ValidateFilter(TaskBoardFilter filter)
    {
        Dictionary<string, string>? errors = null;
        if (filter.Status.HasValue && !Enum.IsDefined(filter.Status.Value))
        {
            errors ??= new Dictionary<string, string>(StringComparer.Ordinal);
            errors[nameof(TaskItem.Status)] = "Choose All, To Do, In Progress, or Done.";
        }

        if (filter.Priority.HasValue && !Enum.IsDefined(filter.Priority.Value))
        {
            errors ??= new Dictionary<string, string>(StringComparer.Ordinal);
            errors[nameof(TaskItem.Priority)] = "Choose All, Low, Medium, or High.";
        }

        return errors;
    }

    private static TaskItemSummary ToSummary(TaskItem entity, DateTime manilaNow)
    {
        var (urgency, urgencyLabel) = TaskItemValidator.ComputeUrgency(entity.Status, entity.DueDate, entity.DueTime, manilaNow);
        return new TaskItemSummary(
            entity.Id,
            entity.WorkItemId,
            entity.Title,
            entity.Status,
            entity.Priority,
            entity.Description,
            entity.DueDate,
            urgency,
            urgencyLabel,
            entity.CompletedAtUtc,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.DueTime);
    }
}
