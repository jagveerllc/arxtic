using Arxtic.Application.Usage;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Sweeps;

/// <summary>
/// Queues <see cref="JobKind.RunSection"/> jobs for Active sections whose pending change is due
/// (<see cref="LiveSection.DueAt"/>: <c>LiveSections:DebounceSeconds</c> after the change for On change sections, the
/// next slot in their time zone for Daily and Weekly ones). The query leaves out what can't be queued now, so nothing
/// waits behind it: runs that need the model while AI is off, the workspace's plan lacks <c>ai</c> or the workspace
/// reached its daily cap (<see cref="ModelCallCaps"/>; they stay pending), sections with a run queued or
/// running, and those whose last run job failed within <c>Worker:FailureBackoffMinutes</c>.
/// </summary>
public sealed class SectionRhythmSweep(
    ILiveSectionRepository sections,
    IUpdateJobRepository jobs,
    IWorkspaceRepository workspaces,
    ModelCallCaps modelCalls,
    IOptions<AiOptions> ai,
    IOptions<WorkerOptions> worker,
    TimeProvider time,
    ILogger<SectionRhythmSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 200;

    public string Name => "section rhythms";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        // Workspaces whose sections can't call the model now: no ai in the plan, or the daily cap reached.
        var withoutAi = new List<Guid>();
        if (ai.Value.Enabled)
        {
            foreach (var workspaceId in await sections.ListDueWorkspacesAsync(now, cancellationToken))
            {
                var workspace = await workspaces.GetByIdAsync(workspaceId, cancellationToken);
                if (workspace is null || !workspace.PlanAt(time).HasFeature(EntitlementKeys.Features.Ai)
                    || await modelCalls.ReachedAsync(workspaceId, ModelCaller.LiveSections, cancellationToken))
                    withoutAi.Add(workspaceId);
            }
        }

        var due = await sections.ListDueAsync(
            new DueQuery(now, !ai.Value.Enabled, withoutAi, now - FailureBackoff.From(worker.Value)), BatchSize, cancellationToken);
        var queued = 0;
        foreach (var section in due)
        {
            try
            {
                var trigger = SectionRunPolicy.DueTrigger(section);
                var requester = trigger is TriggerType.Manual or TriggerType.SettingsChange ? section.InputsChangedByUserId : null;
                await jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section.Id, trigger, now, requester), cancellationToken);
                queued++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't queue a run of live section {SectionId}", section.Id);
            }
        }
        if (queued > 0)
            logger.LogInformation("Queued {Count} section runs", queued);
    }
}
