using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources;

/// <summary>Asks for a source check (CONTRACTS C32): what hooks, inbound mail and Check now use.</summary>
public interface ISourceCheckRequests
{
    /// <summary>Asks for a check of the source soon. It never calls the model, and never runs the check inline.</summary>
    Task<CheckRequestResult> RequestAsync(Guid sourceId, TriggerType trigger, Guid? requestedByUserId, CancellationToken ct);
}

public sealed record CheckRequestResult(CheckRequestOutcome Outcome, Guid? JobId);

public enum CheckRequestOutcome { Queued, Merged, AfterRunning, NotRead, BackingOff }

/// <summary>
/// <see cref="ISourceCheckRequests"/>, by C32's rules in order. Only a <see cref="JobKind.CheckSource"/> job is ever
/// queued: the check then marks the sections reading the source, and their rhythm and debounce decide when they run.
/// <list type="number">
/// <item><b>NotRead</b> (Webhook): no Active section reads the source (the sweep's own filter). Nothing happens.</item>
/// <item><b>BackingOff</b> (Webhook): its last check job failed for good less than <c>Worker:FailureBackoffMinutes</c> ago.</item>
/// <item><b>Merged</b>: a queued check does the work (a Manual request brings it forward).</item>
/// <item><b>AfterRunning</b>: a check is running. <c>HookPendingAt</c> makes the source due again when it ends.</item>
/// <item><b>Queued</b>: a new check, no sooner than <c>Sources:Hooks:MinSecondsBetweenChecks</c> after the last one.</item>
/// </list>
/// </summary>
public sealed class SourceCheckRequests(
    ISourceRepository sources,
    ILiveSectionRepository sections,
    IUpdateJobRepository jobs,
    IOptions<SourceHooksOptions> hooks,
    IOptions<WorkerOptions> worker,
    TimeProvider time,
    ILogger<SourceCheckRequests> logger) : ISourceCheckRequests
{
    public async Task<CheckRequestResult> RequestAsync(Guid sourceId, TriggerType trigger, Guid? requestedByUserId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (trigger == TriggerType.Webhook)
        {
            if (!await sections.IsSourceReadAsync(sourceId, ct))
                return Answer(sourceId, CheckRequestOutcome.NotRead, null);

            var latest = await jobs.GetLatestAsync(JobKind.CheckSource, sourceId, ct);
            if (latest is { Status: UpdateJobStatus.Failed, CompletedAtUtc: { } failedAt } && failedAt > now - FailureBackoff.From(worker.Value))
                return Answer(sourceId, CheckRequestOutcome.BackingOff, latest.Id);
        }

        var active = await jobs.GetActiveAsync(JobKind.CheckSource, sourceId, ct);
        if (active is { Status: UpdateJobStatus.Running })
            return await AfterRunningAsync(sourceId, active, now, ct);

        var lastFetched = (await sources.GetByIdAsync(sourceId, ct))?.LastFetchedAtUtc;
        var scheduledFor = lastFetched is { } last && last + hooks.Value.MinTimeBetweenChecks > now
            ? last + hooks.Value.MinTimeBetweenChecks
            : now;
        var request = new UpdateJob(JobKind.CheckSource, sourceId, trigger, scheduledFor, requestedByUserId);
        var job = await jobs.EnqueueAsync(request, ct);
        if (job.Id == request.Id)
            return Answer(sourceId, CheckRequestOutcome.Queued, job.Id);
        // A worker may have claimed the queued job before the request reached it.
        if (job.Status == UpdateJobStatus.Running)
            return await AfterRunningAsync(sourceId, job, now, ct);
        // Merged into a check queued for another reason: HookPendingAt tells that check a hook reported a change.
        if (trigger == TriggerType.Webhook && job.Trigger != TriggerType.Webhook)
            await sources.MarkHookPendingAsync(sourceId, now, ct);
        return Answer(sourceId, CheckRequestOutcome.Merged, job.Id);
    }

    private async Task<CheckRequestResult> AfterRunningAsync(Guid sourceId, UpdateJob running, DateTime now, CancellationToken ct)
    {
        await sources.MarkHookPendingAsync(sourceId, now, ct);
        return Answer(sourceId, CheckRequestOutcome.AfterRunning, running.Id);
    }

    private CheckRequestResult Answer(Guid sourceId, CheckRequestOutcome outcome, Guid? jobId)
    {
        logger.LogDebug("Check of source {SourceId} requested: {Outcome}", sourceId, outcome);
        return new CheckRequestResult(outcome, jobId);
    }
}
