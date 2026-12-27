using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Worker;

/// <summary>
/// Runs one kind of job (<see cref="UpdateJobKind"/>). <see cref="JobProcessorService"/> claims queued jobs and hands
/// each to the first handler that accepts it; a job no handler accepts fails without retries.
/// </summary>
public interface IJobHandler
{
    /// <summary>Whether this handler runs <paramref name="job"/>.</summary>
    bool CanRun(UpdateJob job);

    /// <summary>
    /// Does the work. Returning marks the job done. <see cref="JobFailedException"/>, a usage refusal
    /// (<c>UsageRejectedException</c>) or a <c>ProblemException</c> with status 402 or 403 fails it for good; any other
    /// exception retries it with backoff until its attempts run out.
    /// </summary>
    Task RunAsync(UpdateJob job, CancellationToken cancellationToken);

    /// <summary>
    /// The workspace the job's target belongs to, or null when the target is gone. The job's progress stream is
    /// only shown to members of it.
    /// </summary>
    Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken);

    /// <summary>
    /// The document the job works on, for one that does: its progress is then only shown to people who may read the document, which
    /// can be restricted (C16.8). Null (the default) for a job of the whole workspace or a project.
    /// </summary>
    Task<Guid?> GetDocumentIdAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);

    /// <summary>
    /// The job's worker stopped while running it, and recovery queued it again or failed it (<paramref name="job"/>
    /// shows which): the handler puts its target back in order. Nothing by default.
    /// </summary>
    Task RecoveredAsync(UpdateJob job, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// How far a running job got, for its progress stream (C11): items done of a total. Null (the default) for kinds
    /// that don't count.
    /// </summary>
    Task<JobProgress?> GetProgressAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<JobProgress?>(null);
}

/// <summary>A running job's progress: <see cref="Done"/> items of <see cref="Total"/>.</summary>
public sealed record JobProgress(int Done, int Total);

/// <summary>
/// Fails the job for good with this message, without retries: the handler already recorded the failure on its target
/// (an archive that isn't a valid zip fails the same way every time).
/// </summary>
public sealed class JobFailedException(string message) : Exception(message);
