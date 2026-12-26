using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Pipeline.Sweeps;

/// <summary>
/// Keeps each section's status in line with its document (CONTRACTS C11), against the projections the collab service
/// stores (<c>document_projections.section_ids</c>):
/// <list type="bullet">
/// <item>a section whose node was deleted is detached;</item>
/// <item>one whose node came back (undo) is attached again, paused when the workspace is at its
/// <c>live_sections</c> limit, so undo never fails and the limit holds;</item>
/// <item>one that isn't placed yet (the editor inserts it, or the collab service's answer was lost) is placed once
/// its node arrives. If none does within <see cref="UnplacedGrace"/> it is detached, so a node that syncs later (an
/// editor that was offline, a collab answer that was lost) still finds it, re-attached like an undo and given its
/// first fill. One whose node never arrived is deleted <see cref="AbandonedAfter"/> after it was detached.</item>
/// </list>
/// </summary>
public sealed class SectionPlacementSweep(
    ILiveSectionRepository sections,
    IWorkspaceRepository workspaces,
    DocumentLiveSections cleanup,
    IUpdateJobRepository jobs,
    TimeProvider time,
    ILogger<SectionPlacementSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 500;

    /// <summary>How long a section that isn't placed may wait for its node.</summary>
    public static readonly TimeSpan UnplacedGrace = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A placed section missing from a projection stored after its placement is detached once it was placed this long
    /// ago: by then the collab service has stored the document as it is after the placement (a projection stored a
    /// moment before, or on a clock slightly ahead, can't detach a section that is there). A node deleted moments after
    /// its placement is detached on the next sweep past the margin, with no later edit needed.
    /// </summary>
    public static readonly TimeSpan ProjectionMargin = TimeSpan.FromSeconds(30);

    /// <summary>How long a section whose node never arrived is kept, detached, for a node that syncs late.</summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(30);

    public string Name => "section placement";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var changes = await sections.ListPlacementChangesAsync(now - ProjectionMargin, now - UnplacedGrace, BatchSize, cancellationToken);
        if (changes.Count > 0)
            await ApplyAllAsync(changes, now, cancellationToken);
        await DeleteAbandonedAsync(now, cancellationToken);
    }

    private async Task ApplyAllAsync(IReadOnlyList<SectionPlacement> changes, DateTime now, CancellationToken cancellationToken)
    {
        var byId = (await sections.ListByIdsAsync(changes.Select(c => c.SectionId).ToList(), cancellationToken)).ToDictionary(s => s.Id);
        foreach (var change in changes)
        {
            if (!byId.TryGetValue(change.SectionId, out var section))
                continue;
            try
            {
                await ApplyAsync(section, change.InDocument, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't update the placement of live section {SectionId}", section.Id);
            }
        }
    }

    private async Task ApplyAsync(LiveSection section, bool inDocument, DateTime now, CancellationToken cancellationToken)
    {
        if (inDocument)
        {
            var wasDetached = section.Status == LiveSectionStatus.Detached;
            var neverPlaced = section.PlacedAt is null;
            // Back at the limit: paused for it, also when a person had paused it (the reason the UI shows).
            var paused = wasDetached && await AtLimitAsync(section, cancellationToken);
            await SectionWrites.SaveAsync(sections, [section], s => s.MarkPlaced(now, paused), cancellationToken);
            if (wasDetached)
                logger.LogInformation("Live section {SectionId} is back in document {DocumentId}{Paused}",
                    section.Id, section.DocumentId, paused ? ", paused: the workspace is at its live_sections limit" : "");
            // A node that synced after the first fill gave up waiting: it fills now.
            if (neverPlaced && wasDetached && section.IsActive && section.LastRunAt is null &&
                (section.SourceIds().Any() || section.UpstreamSectionIds().Any()))
                await jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section.Id, TriggerType.FirstFill, now, section.CreatedByUserId), cancellationToken);
            return;
        }

        // Its node is gone, or never arrived: detached, so a late node (or an undo) brings it back.
        await SectionWrites.SaveAsync(sections, [section], s => s.Detach(now), cancellationToken);
        logger.LogInformation(section.PlacedAt is null
                ? "Live section {SectionId} never arrived in document {DocumentId}; detached until its node does"
                : "Live section {SectionId} left document {DocumentId}; detached",
            section.Id, section.DocumentId);
    }

    /// <summary>Deletes the sections whose node never arrived, <see cref="AbandonedAfter"/> after they were detached.</summary>
    private async Task DeleteAbandonedAsync(DateTime now, CancellationToken cancellationToken)
    {
        var abandoned = await sections.ListAbandonedAsync(now - AbandonedAfter, BatchSize, cancellationToken);
        if (abandoned.Count == 0)
            return;
        await cleanup.DeleteJobsAndRunsAsync(abandoned, cancellationToken);
        foreach (var section in await sections.ListByIdsAsync(abandoned, cancellationToken))
            await sections.DeleteAsync(section, cancellationToken);
        await sections.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Deleted {Count} live sections whose node never arrived", abandoned.Count);
    }

    /// <summary>Whether the workspace already has as many non-detached sections as its limit allows.</summary>
    private async Task<bool> AtLimitAsync(LiveSection section, CancellationToken cancellationToken)
    {
        var workspace = await workspaces.GetByIdAsync(section.WorkspaceId, cancellationToken);
        if (workspace is null || workspace.PlanAt(time).Limit(EntitlementKeys.Limits.LiveSections) is not { } max)
            return false;
        return await sections.CountInWorkspaceAsync(section.WorkspaceId, cancellationToken) >= max;
    }
}
