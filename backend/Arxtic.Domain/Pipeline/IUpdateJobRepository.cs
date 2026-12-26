namespace Arxtic.Domain.Pipeline;

public interface IUpdateJobRepository
{
    /// <summary>
    /// Atomically claims the next queued job of <paramref name="lane"/>'s kinds (<see cref="JobLanes"/>) and counts its
    /// attempt, with optimistic concurrency. Null when no job is waiting.
    /// </summary>
    Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues <paramref name="job"/> unless a job of the same kind for the same target is already queued or running;
    /// then that job does the work instead (a queued one takes the request's earlier time, and a manual request's
    /// trigger and requester: <see cref="UpdateJob.MergeRequest"/>). Returns the job that does the work. A unique
    /// index on queued jobs per kind and target settles two requests made at once. With <paramref name="merge"/>
    /// false an existing job is returned unchanged, so a manual run can transfer its requester and hold together.
    /// </summary>
    Task<UpdateJob> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken = default, bool merge = true);

    /// <summary>
    /// Retrieve a job by its unique identifier.
    /// </summary>
    Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The queued or running job of this kind for the target, if there is one.</summary>
    Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default);

    /// <summary>The most recently created job of this kind for the target.</summary>
    Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Running pipeline jobs whose last sign of life (<see cref="UpdateJob.HeartbeatAtUtc"/>, else
    /// <see cref="UpdateJob.StartedAtUtc"/>) is before the cutoff.
    /// </summary>
    Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the worker <paramref name="lockId"/> still runs attempt <paramref name="attempt"/> of the job (sets
    /// <see cref="UpdateJob.HeartbeatAtUtc"/>, which no concurrency token covers). False when the job is no longer that
    /// attempt's: recovered, postponed or finished.
    /// </summary>
    Task<bool> BeatAsync(Guid jobId, string lockId, int attempt, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    /// <summary>Running jobs of <paramref name="lane"/> silent since before the cutoff; without a lane, the pipeline's.</summary>
    Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, JobLane lane, CancellationToken cancellationToken = default) =>
        lane == JobLane.Pipeline ? ListStuckRunningAsync(startedBeforeUtc, cancellationToken) : Task.FromResult<IReadOnlyList<UpdateJob>>([]);

    /// <summary>
    /// Delete all jobs for the given target.
    /// </summary>
    Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes finished jobs (done, failed, canceled) created before <paramref name="createdBeforeUtc"/>, keeping
    /// the latest job of each kind and target. Returns how many were deleted.
    /// </summary>
    Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// The queued and running jobs of each kind that has any, as of <paramref name="nowUtc"/>, in one query (the job
    /// queue's gauges). "Due" is what <see cref="ClaimNextJobAsync"/> would claim.
    /// </summary>
    Task<IReadOnlyList<JobQueueCount>> CountQueueAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<JobQueueCount>>([]);

    /// <summary>
    /// Persist all pending changes.
    /// </summary>
    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the pending changes, or returns false when a job changed meanwhile (another worker recovered or
    /// finished it); the jobs are then as stored, without the changes.
    /// </summary>
    async Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await SaveChangesAsync(cancellationToken);
        return true;
    }
}
