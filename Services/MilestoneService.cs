using System.Data;
using BitSprint.Data;
using BitSprint.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BitSprint.Services;

public sealed class MilestoneService(
    IDbContextFactory<PostgresIdentityDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<MilestoneService> logger)
{
    public async Task<MilestoneOperationResult<MilestoneListSnapshot>> ListAsync(
        string? ownerId,
        Guid workItemId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return MilestoneOperationResult<MilestoneListSnapshot>.Denied();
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
                return MilestoneOperationResult<MilestoneListSnapshot>.Missing();
            }

            var entities = await db.Milestones
                .AsNoTracking()
                .Where(m => m.WorkItemId == workItemId
                    && m.WorkItem.OwnerId == ownerId
                    && m.WorkItem.Type == WorkItemType.Project)
                .OrderBy(m => m.TargetDate)
                .ThenBy(m => m.TargetTime == null ? 1 : 0)
                .ThenBy(m => m.TargetTime)
                .ThenBy(m => m.CreatedAtUtc)
                .ThenBy(m => m.Id)
                .ToListAsync(cancellationToken);

            var completedCount = entities.Count(m => m.IsCompleted);
            var counts = new MilestoneCounts(entities.Count, completedCount);
            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            var summaries = entities
                .Select(m => ToSummary(m, manilaNow))
                .ToList();

            return MilestoneOperationResult<MilestoneListSnapshot>.Ok(
                new MilestoneListSnapshot(workItemId, counts, summaries));
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("Milestone list failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return MilestoneOperationResult<MilestoneListSnapshot>.Unavailable();
        }
    }

    public async Task<MilestoneOperationResult<MilestoneSummary>> CreateAsync(
        string? ownerId,
        Guid workItemId,
        MilestoneInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return MilestoneOperationResult<MilestoneSummary>.Denied();
        }

        var validation = MilestoneValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return MilestoneOperationResult<MilestoneSummary>.Invalid(validation.Errors);
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            // WorkItemService.UpdateAsync also uses Serializable so Project-to-Assignment cannot race milestone creation.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var projectExists = await db.WorkItems
                .AsNoTracking()
                .AnyAsync(
                    w => w.Id == workItemId && w.OwnerId == ownerId && w.Type == WorkItemType.Project,
                    cancellationToken);

            if (!projectExists)
            {
                return MilestoneOperationResult<MilestoneSummary>.Missing();
            }

            var normalized = validation.Normalized;
            var now = timeProvider.GetUtcNow();
            var entity = new Milestone
            {
                Id = Guid.CreateVersion7(),
                WorkItemId = workItemId,
                Title = normalized.Title,
                TargetDate = normalized.TargetDate,
                TargetTime = normalized.TargetTime,
                IsCompleted = false,
                CompletedAtUtc = null,
                CreatedAtUtc = now,
            };

            db.Milestones.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            return MilestoneOperationResult<MilestoneSummary>.Ok(ToSummary(entity, manilaNow));
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return MilestoneOperationResult<MilestoneSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("Milestone create failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return MilestoneOperationResult<MilestoneSummary>.Unavailable();
        }
    }

    public async Task<MilestoneOperationResult<MilestoneSummary>> UpdateAsync(
        string? ownerId,
        Guid workItemId,
        Guid milestoneId,
        MilestoneInput input,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return MilestoneOperationResult<MilestoneSummary>.Denied();
        }

        var validation = MilestoneValidator.ValidateAndNormalize(input);
        if (!validation.IsValid || validation.Normalized is null)
        {
            return MilestoneOperationResult<MilestoneSummary>.Invalid(validation.Errors);
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await db.Milestones
                .FirstOrDefaultAsync(
                    m => m.Id == milestoneId
                        && m.WorkItemId == workItemId
                        && m.WorkItem.OwnerId == ownerId
                        && m.WorkItem.Type == WorkItemType.Project,
                    cancellationToken);

            if (entity is null)
            {
                return MilestoneOperationResult<MilestoneSummary>.Missing();
            }

            var normalized = validation.Normalized;
            entity.Title = normalized.Title;
            entity.TargetDate = normalized.TargetDate;
            entity.TargetTime = normalized.TargetTime;

            await db.SaveChangesAsync(cancellationToken);

            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            return MilestoneOperationResult<MilestoneSummary>.Ok(ToSummary(entity, manilaNow));
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return MilestoneOperationResult<MilestoneSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("Milestone update failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return MilestoneOperationResult<MilestoneSummary>.Unavailable();
        }
    }

    public async Task<MilestoneOperationResult<MilestoneSummary>> SetCompletionAsync(
        string? ownerId,
        Guid workItemId,
        Guid milestoneId,
        bool isCompleted,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return MilestoneOperationResult<MilestoneSummary>.Denied();
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await db.Milestones
                .FirstOrDefaultAsync(
                    m => m.Id == milestoneId
                        && m.WorkItemId == workItemId
                        && m.WorkItem.OwnerId == ownerId
                        && m.WorkItem.Type == WorkItemType.Project,
                    cancellationToken);

            if (entity is null)
            {
                return MilestoneOperationResult<MilestoneSummary>.Missing();
            }

            var manilaNow = WorkItemValidator.GetManilaNow(timeProvider);
            if (entity.IsCompleted == isCompleted)
            {
                return MilestoneOperationResult<MilestoneSummary>.Ok(ToSummary(entity, manilaNow));
            }

            entity.IsCompleted = isCompleted;
            entity.CompletedAtUtc = isCompleted ? timeProvider.GetUtcNow() : null;

            await db.SaveChangesAsync(cancellationToken);

            return MilestoneOperationResult<MilestoneSummary>.Ok(ToSummary(entity, manilaNow));
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return MilestoneOperationResult<MilestoneSummary>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("Milestone toggle failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return MilestoneOperationResult<MilestoneSummary>.Unavailable();
        }
    }

    public async Task<MilestoneOperationResult<bool>> DeleteAsync(
        string? ownerId,
        Guid workItemId,
        Guid milestoneId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return MilestoneOperationResult<bool>.Denied();
        }

        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await db.Milestones
                .FirstOrDefaultAsync(
                    m => m.Id == milestoneId
                        && m.WorkItemId == workItemId
                        && m.WorkItem.OwnerId == ownerId
                        && m.WorkItem.Type == WorkItemType.Project,
                    cancellationToken);

            if (entity is null)
            {
                return MilestoneOperationResult<bool>.Missing();
            }

            db.Milestones.Remove(entity);
            await db.SaveChangesAsync(cancellationToken);
            return MilestoneOperationResult<bool>.Ok(true);
        }
        catch (DbUpdateConcurrencyException exception) when (exception.InnerException is not PostgresException)
        {
            return MilestoneOperationResult<bool>.Missing();
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            logger.LogWarning("Milestone delete failed due to storage error ({ExceptionType}).", exception.GetType().Name);
            return MilestoneOperationResult<bool>.Unavailable();
        }
    }

    private static MilestoneSummary ToSummary(Milestone entity, DateTime manilaNow)
    {
        var (state, label) = MilestoneValidator.ComputeState(entity.IsCompleted, entity.TargetDate, entity.TargetTime, manilaNow);
        return new MilestoneSummary(
            entity.Id,
            entity.WorkItemId,
            entity.Title,
            entity.TargetDate,
            entity.IsCompleted,
            entity.CompletedAtUtc,
            entity.CreatedAtUtc,
            state,
            label,
            entity.TargetTime);
    }
}
