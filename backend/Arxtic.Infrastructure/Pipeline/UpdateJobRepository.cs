using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Arxtic.Infrastructure.Pipeline;

public class UpdateJobRepository : IUpdateJobRepository
{
    private readonly PipelineDbContext _dbContext;
    private readonly ILogger<UpdateJobRepository> _logger;

    public UpdateJobRepository(PipelineDbContext dbContext, ILogger<UpdateJobRepository> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <summary>How many times a claim that lost a race to another worker tries the next job at once.</summary>
    public const int ClaimTries = 5;

    /// <summary>
    /// Atomically claim the next queued job using optimistic concurrency.
    /// Finds the oldest Queued job where AttemptCount &lt; MaxAttempts,
    /// sets it to Running, and persists. If another worker claimed it first, the next one is tried at once
    /// (at most <see cref="ClaimTries"/> times); null means no job is waiting.
    /// </summary>
    public async Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= ClaimTries; attempt++)
        {
            var job = await InLane(_dbContext.UpdateJobs, lane)
                .Where(j => j.Status == UpdateJobStatus.Queued
                            && j.AttemptCount < j.MaxAttempts
                            && j.ScheduledFor <= DateTime.UtcNow)
                .OrderBy(j => j.CreatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            if (job is null)
                return null;

            try
            {
                job.Claim(lockId);
                await _dbContext.SaveChangesAsync(cancellationToken);

                _logger.LogInformation(
                    "Claimed job {JobId} for target {TargetId} with lock {LockId}",
                    job.Id, job.TargetId, lockId);

                return job;
            }
            catch (DbUpdateConcurrencyException)
            {
                _logger.LogDebug(
                    "Concurrency conflict when claiming job {JobId} — another worker claimed it first; trying the next one",
                    job.Id);

                // Detach the entity so the context is clean, and the next query reads the job as stored
                _dbContext.Entry(job).State = EntityState.Detached;
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<JobQueueCount>> CountQueueAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
        await _dbContext.UpdateJobs.AsNoTracking()
            .Where(j => j.Status == UpdateJobStatus.Queued || j.Status == UpdateJobStatus.Running)
            .GroupBy(j => j.Kind)
            .Select(g => new JobQueueCount(
                g.Key,
                g.Count(j => j.Status == UpdateJobStatus.Queued && j.AttemptCount < j.MaxAttempts && j.ScheduledFor <= nowUtc),
                g.Count(j => j.Status == UpdateJobStatus.Queued && j.ScheduledFor > nowUtc),
                g.Count(j => j.Status == UpdateJobStatus.Running),
                g.Where(j => j.Status == UpdateJobStatus.Queued && j.AttemptCount < j.MaxAttempts && j.ScheduledFor <= nowUtc)
                    .Min(j => (DateTime?)j.ScheduledFor)))
            .ToListAsync(cancellationToken);

    public async Task<UpdateJob> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken = default, bool merge = true)
    {
        var existing = await GetActiveAsync(job.Kind, job.TargetId, cancellationToken);
        if (existing is not null)
            return merge ? await MergeAsync(existing, job, cancellationToken) : existing;

        _logger.LogDebug(
            "Enqueuing {Kind} job {JobId} for target {TargetId} (trigger: {Trigger})",
            job.Kind, job.Id, job.TargetId, job.Trigger);
        await _dbContext.UpdateJobs.AddAsync(job, cancellationToken);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return job;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request queued the same work a moment ago: that job does it.
            _dbContext.Entry(job).State = EntityState.Detached;
            existing = await GetActiveAsync(job.Kind, job.TargetId, cancellationToken);
            if (existing is null)
                throw new DbUpdateException("A job for this target was queued and finished at once; try again.", ex);
            return merge ? await MergeAsync(existing, job, cancellationToken) : existing;
        }
    }

    private async Task<UpdateJob> MergeAsync(UpdateJob existing, UpdateJob request, CancellationToken cancellationToken)
    {
        existing.MergeRequest(request.Trigger, request.ScheduledFor, request.RequestedByUserId);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A worker claimed it meanwhile; it runs as it is.
            await _dbContext.Entry(existing).ReloadAsync(cancellationToken);
        }
        return existing;
    }

    public async Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _dbContext.UpdateJobs.FindAsync(new object[] { id }, cancellationToken);
    }

    public Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) =>
        _dbContext.UpdateJobs
            .Where(j => j.Kind == kind && j.TargetId == targetId
                        && (j.Status == UpdateJobStatus.Queued || j.Status == UpdateJobStatus.Running))
            .OrderByDescending(j => j.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) =>
        _dbContext.UpdateJobs
            .Where(j => j.Kind == kind && j.TargetId == targetId)
            .OrderByDescending(j => j.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) =>
        ListStuckRunningAsync(startedBeforeUtc, JobLane.Pipeline, cancellationToken);

    public async Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, JobLane lane, CancellationToken cancellationToken = default)
    {
        return await InLane(_dbContext.UpdateJobs, lane)
            .Where(j => j.Status == UpdateJobStatus.Running
                        && j.StartedAtUtc != null
                        && (j.HeartbeatAtUtc ?? j.StartedAtUtc) < startedBeforeUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> BeatAsync(Guid jobId, string lockId, int attempt, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        return await _dbContext.UpdateJobs
            .Where(j => j.Id == jobId && j.Status == UpdateJobStatus.Running && j.LockedBy == lockId && j.AttemptCount == attempt)
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.HeartbeatAtUtc, now), cancellationToken) > 0;
    }

    /// <summary>The jobs of one lane: the archive kinds, or every other kind.</summary>
    private static IQueryable<UpdateJob> InLane(IQueryable<UpdateJob> jobs, JobLane lane)
    {
        var archive = JobLanes.ArchiveKinds.ToArray();
        return lane == JobLane.Archive ? jobs.Where(j => archive.Contains(j.Kind)) : jobs.Where(j => !archive.Contains(j.Kind));
    }

    public async Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default)
    {
        await _dbContext.UpdateJobs
            .Where(j => j.TargetId == targetId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.SpecifyKind(createdBeforeUtc, DateTimeKind.Utc);
        return await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "UpdateJobs" AS j
            WHERE j."Status" IN ('Done', 'Failed', 'Canceled') AND j."CreatedAtUtc" < {cutoff}
              AND EXISTS (
                SELECT 1 FROM "UpdateJobs" AS k
                WHERE k."Kind" = j."Kind" AND k."TargetId" = j."TargetId"
                  AND (k."CreatedAtUtc", k."Id") > (j."CreatedAtUtc", j."Id"))
            """, cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            foreach (var entry in ex.Entries)
                await entry.ReloadAsync(CancellationToken.None);
            return false;
        }
    }
}
