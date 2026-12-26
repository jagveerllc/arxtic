using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Pipeline;

/// <summary>
/// Runs <see cref="JobKind.CheckSource"/> jobs (CONTRACTS C10, C11): checks the source once with
/// <see cref="ISourceChecker"/>. Every section reading it that hasn't seen the snapshot the check reports (new
/// content, or the latest successful snapshot when nothing changed) is marked inputs changed, and Add new items
/// sections learn its new items; their rhythm then decides when they run. A failed check changes no section: the
/// checker has recorded the failure and rescheduled the source. A Busy check is queued again shortly, without counting
/// as an attempt.
/// </summary>
public sealed class CheckSourceJobHandler(
    ISourceChecker checker,
    SectionChanges changes,
    ISourceRepository sources,
    IProjectRepository projects,
    IUpdateJobRepository jobs,
    ILogger<CheckSourceJobHandler> logger,
    Retrieval.ISnapshotEmbeddingQueue? embeddings = null) : IJobHandler
{
    /// <summary>How long a Busy check waits before it is tried again, at least.</summary>
    public static readonly TimeSpan BusyDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a Busy check waits: <see cref="BusyDelay"/>, or the provider's <c>Retry-After</c> when longer, at most
    /// <see cref="SourceChecker.MaxBusyDelay"/> (CONTRACTS C31.3).
    /// </summary>
    public static TimeSpan Postponement(SourceCheckResult result)
    {
        var delay = result.RetryAfter is { } wait && wait > BusyDelay ? wait : BusyDelay;
        return delay > SourceChecker.MaxBusyDelay ? SourceChecker.MaxBusyDelay : delay;
    }

    public bool CanRun(UpdateJob job) => job.Kind == JobKind.CheckSource;

    public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        job.SetPhase(JobPhases.CheckingSources);
        await jobs.SaveChangesAsync(cancellationToken);

        var result = await checker.CheckAsync(job.TargetId, Reason(job.Trigger), cancellationToken);
        switch (result.Outcome)
        {
            case SourceCheckOutcome.Busy:
                throw new JobPostponedException(Postponement(result), result.Error ?? "The source checker is busy.");

            case SourceCheckOutcome.Failed:
                logger.LogInformation("Checking source {SourceId} failed: {Error}", job.TargetId, result.Error);
                return;
        }

        // Changed, or Unchanged (pointing at the latest successful snapshot): readers that haven't seen it are marked.
        // So a retry after a failure between storing the snapshot and marking still marks them.
        if (result.SnapshotId is { } snapshotId)
            await changes.SourceCheckedAsync(job.TargetId, snapshotId, cancellationToken);

        // Retrieval (C43.3): a long new snapshot is embedded now, before the runs it brings read it. Never fails the check.
        if (result is { Outcome: SourceCheckOutcome.Changed, SnapshotId: { } changed } && embeddings is not null)
        {
            try
            {
                await embeddings.QueueIfLongAsync(changed, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't queue the embedding of snapshot {SnapshotId}", changed);
            }
        }
    }

    public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        var source = await sources.GetByIdAsync(job.TargetId, cancellationToken);
        return source is null ? null : (await projects.GetByIdAsync(source.ProjectId, cancellationToken))?.WorkspaceId;
    }

    internal static SourceCheckReason Reason(TriggerType trigger) => trigger switch
    {
        TriggerType.Manual => SourceCheckReason.Manual,
        TriggerType.FirstFill => SourceCheckReason.FirstFill,
        TriggerType.Webhook => SourceCheckReason.Webhook,
        _ => SourceCheckReason.Schedule
    };
}

/// <summary>The phases a running job reports on its progress stream (CONTRACTS C11).</summary>
public static class JobPhases
{
    public const string CheckingSources = "checking_sources";
    public const string CallingLlm = "calling_llm";
    public const string Applying = "applying";

    /// <summary>Set when a run job finishes, so the stream tells a successful run from one that found nothing.</summary>
    public const string NoChange = "no_change";
    public const string Skipped = "skipped";

    /// <summary>A run that ended Failed without throwing (its edits all conflicted, twice): the stream says <c>failed</c>.</summary>
    public const string Failed = "failed";
}
