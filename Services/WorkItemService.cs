using BitSprint.Data;
using BitSprint.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Services;

public sealed class WorkItemService(
    IDbContextFactory<PostgresIdentityDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<WorkItemService> logger)
{
    public async Task<WorkItemResult<IReadOnlyList<WorkItemSummary>>> ListAsync(
        string? ownerId,
        WorkItemType? typeFilter = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return WorkItemResult<IReadOnlyList<WorkItemSummary>>.Denied();
        }

        if (typeFilter.HasValue && !Enum.IsDefined(typeFilter.Value))
        {
            return WorkItemResult<IReadOnlyList<WorkItemSummary>>.Invalid(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [nameof(WorkItem.Type)] = "Choose All, Project, or Assignment."
                });
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var query = db.WorkItems
                .AsNoTracking()
                .Where(item => item.OwnerId == ownerId);

            if (typeFilter.HasValue)
            {
                var selectedType = typeFilter.Value;
                query = query.Where(item => item.Type == selectedType);
            }

            var items = await query
                .OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id)
                .Select(item => new WorkItemSummary(
                    item.Id,
                    item.Title,
                    item.Type,
                    item.Description,
                    item.DueDate,
                    item.CreatedAtUtc,
                    item.UpdatedAtUtc))
                .ToListAsync(cancellationToken);

            return WorkItemResult<IReadOnlyList<WorkItemSummary>>.Ok(items);
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("WorkItem list failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return WorkItemResult<IReadOnlyList<WorkItemSummary>>.Unavailable();
        }
    }

    public async Task<WorkItemResult<WorkItemSummary>> GetByIdAsync(
        string? ownerId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return WorkItemResult<WorkItemSummary>.Denied();
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var item = await db.WorkItems
                .AsNoTracking()
                .Where(w => w.Id == id && w.OwnerId == ownerId)
                .Select(w => new WorkItemSummary(
                    w.Id,
                    w.Title,
                    w.Type,
                    w.Description,
                    w.DueDate,
                    w.CreatedAtUtc,
                    w.UpdatedAtUtc))
                .FirstOrDefaultAsync(cancellationToken);

            return item is null
                ? WorkItemResult<WorkItemSummary>.Missing()
                : WorkItemResult<WorkItemSummary>.Ok(item);
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("WorkItem lookup failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return WorkItemResult<WorkItemSummary>.Unavailable();
        }
    }

    public async Task<WorkItemResult<WorkItemSummary>> CreateAsync(
        string? ownerId,
        WorkItemInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return WorkItemResult<WorkItemSummary>.Denied();
        }

        var validation = WorkItemValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return WorkItemResult<WorkItemSummary>.Invalid(validation.Errors);
        }

        var normalized = validation.Normalized;
        var now = timeProvider.GetUtcNow();
        var entity = new WorkItem
        {
            Id = Guid.CreateVersion7(),
            OwnerId = ownerId,
            Title = normalized.Title,
            Type = normalized.Type,
            Description = normalized.Description,
            DueDate = normalized.DueDate,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            db.WorkItems.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            return WorkItemResult<WorkItemSummary>.Ok(ToSummary(entity));
        }
        catch (DbUpdateConcurrencyException)
        {
            return WorkItemResult<WorkItemSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("WorkItem create failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return WorkItemResult<WorkItemSummary>.Unavailable();
        }
    }

    public async Task<WorkItemResult<WorkItemSummary>> UpdateAsync(
        string? ownerId,
        Guid id,
        WorkItemInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return WorkItemResult<WorkItemSummary>.Denied();
        }

        var validation = WorkItemValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return WorkItemResult<WorkItemSummary>.Invalid(validation.Errors);
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await db.WorkItems
                .FirstOrDefaultAsync(w => w.Id == id && w.OwnerId == ownerId, cancellationToken);

            if (entity is null)
            {
                return WorkItemResult<WorkItemSummary>.Missing();
            }

            var normalized = validation.Normalized;
            entity.Title = normalized.Title;
            entity.Type = normalized.Type;
            entity.Description = normalized.Description;
            entity.DueDate = normalized.DueDate;
            entity.UpdatedAtUtc = timeProvider.GetUtcNow();

            await db.SaveChangesAsync(cancellationToken);
            return WorkItemResult<WorkItemSummary>.Ok(ToSummary(entity));
        }
        catch (DbUpdateConcurrencyException)
        {
            return WorkItemResult<WorkItemSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("WorkItem update failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return WorkItemResult<WorkItemSummary>.Unavailable();
        }
    }

    public async Task<WorkItemResult<bool>> DeleteAsync(
        string? ownerId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return WorkItemResult<bool>.Denied();
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await db.WorkItems
                .FirstOrDefaultAsync(w => w.Id == id && w.OwnerId == ownerId, cancellationToken);

            if (entity is null)
            {
                return WorkItemResult<bool>.Missing();
            }

            db.WorkItems.Remove(entity);
            await db.SaveChangesAsync(cancellationToken);
            return WorkItemResult<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return WorkItemResult<bool>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("WorkItem delete failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return WorkItemResult<bool>.Unavailable();
        }
    }

    private static WorkItemSummary ToSummary(WorkItem entity) =>
        new(
            entity.Id,
            entity.Title,
            entity.Type,
            entity.Description,
            entity.DueDate,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc);
}
