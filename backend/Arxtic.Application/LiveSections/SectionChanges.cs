using Arxtic.Application.Sources;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.LiveSections;

/// <summary>
/// Marks sections "inputs changed" (CONTRACTS C11) when what they read changes, so their rhythm runs them: a source
/// check reported a snapshot a reader hasn't seen, or an upstream section's content changed through an accepted or
/// applied change (pending suggestions don't count). New feed or release items are recorded for Add new items
/// sections. An upstream change travels at most <see cref="LiveSection.MaxUpstreamDepth"/> hops, so even a cycle
/// can't loop.
/// </summary>
public sealed class SectionChanges(
    ILiveSectionRepository sections,
    ISourceSnapshotRepository snapshots,
    IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<SectionChanges> logger)
{
    /// <summary>
    /// A check of <paramref name="sourceId"/> reported <paramref name="snapshotId"/> (the new snapshot when it
    /// changed, the latest successful one when it didn't). Every section reading it that hasn't seen that snapshot is
    /// marked, Add new items sections record the snapshot's items they haven't seen (deduped by key), and the snapshot
    /// is recorded as seen, all in one save: a check that failed after storing the snapshot marks the sections, with
    /// their items, when it is retried. <paramref name="exceptSectionId"/> is a run that checked the source itself and
    /// reads the new content at once. Returns how many sections were marked.
    /// </summary>
    public async Task<int> SourceCheckedAsync(
        Guid sourceId, Guid snapshotId, CancellationToken cancellationToken, Guid? exceptSectionId = null)
    {
        var now = time.GetUtcNow().UtcDateTime;
        // Decided once, before saving: a save that meets a newer version re-applies the same marks.
        var behind = (await sections.ListReadingSourceAsync(sourceId, cancellationToken))
            .Where(s => s.Id != exceptSectionId && !s.HasSeenSnapshot(sourceId, snapshotId))
            .ToList();
        if (behind.Count == 0)
            return 0;

        var adding = behind.Where(s => s.Mode == LiveSectionMode.AddItems).ToList();
        if (adding.Count > 0 && await snapshots.GetByIdAsync(snapshotId, cancellationToken) is { } snapshot)
        {
            foreach (var section in adding)
                await RecordItemsAsync(section, sourceId, await UnseenItemsAsync(section, sourceId, snapshot, cancellationToken), now, cancellationToken);
        }
        await SectionWrites.SaveAsync(sections, behind, section =>
        {
            section.SeeSnapshot(sourceId, snapshotId);
            section.MarkInputsChanged(TriggerType.SourceChange, now, options.Value.Debounce);
        }, cancellationToken);
        logger.LogInformation("Source {SourceId} has snapshot {SnapshotId}: {Count} live sections marked", sourceId, snapshotId, behind.Count);
        return behind.Count;
    }

    /// <summary>
    /// New source inputs of an existing section start from the source's latest snapshot
    /// (<see cref="LiveSectionInput.LastSeenSnapshotId"/>): that snapshot's items are recorded as passed over, so
    /// they're never added later, even once that snapshot is pruned. (A new section's first fill writes the newest of
    /// them instead, and passes over the rest.) Call after the section is saved.
    /// </summary>
    public async Task SeedItemsAsync(LiveSection section, IEnumerable<LiveSectionInput> newInputs, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var input in newInputs.Where(i => i.Kind == SectionInputKind.Source && i.SourceId is not null && i.LastSeenSnapshotId is not null))
        {
            if (await snapshots.GetByIdAsync(input.LastSeenSnapshotId!.Value, cancellationToken) is not { } snapshot)
                continue;
            var keys = snapshot.ItemKeys.Concat(snapshot.Items.Select(i => i.Key)).Distinct(StringComparer.Ordinal);
            var entries = keys
                .Where(key => !string.IsNullOrWhiteSpace(key) && key.Length <= LiveSectionItem.MaxKeyLength)
                .Select(key => snapshot.Items.FirstOrDefault(i => i.Key == key) is { } item
                    ? new LiveSectionItem(section.Id, input.SourceId!.Value, key, item.Title, item.Url, item.PublishedAt, SectionItemState.Skipped, now)
                    : new LiveSectionItem(section.Id, input.SourceId!.Value, key, null, null, null, SectionItemState.Skipped, now))
                .ToList();
            await sections.AddItemsAsync(section.Id, entries, cancellationToken);
        }
    }

    /// <summary>
    /// A run read <paramref name="snapshotId"/> of a source (from its latest content, or a check it made itself): an
    /// Add new items section records the snapshot's items it hasn't seen, and the snapshot is recorded as seen, without
    /// marking the section (it reads the content now). Saved with the run.
    /// </summary>
    public async Task SawSnapshotAsync(LiveSection section, Guid sourceId, Guid snapshotId, CancellationToken cancellationToken)
    {
        if (section.HasSeenSnapshot(sourceId, snapshotId))
            return;
        if (section.Mode == LiveSectionMode.AddItems && await snapshots.GetByIdAsync(snapshotId, cancellationToken) is { } snapshot)
            await RecordItemsAsync(section, sourceId, await UnseenItemsAsync(section, sourceId, snapshot, cancellationToken),
                time.GetUtcNow().UtcDateTime, cancellationToken);
        section.SeeSnapshot(sourceId, snapshotId);
    }

    /// <summary>
    /// The items of <paramref name="snapshot"/> (CONTRACTS C10 snapshot items) that weren't in the snapshot the section
    /// last saw; all of them when it saw none (a source's first snapshot).
    /// </summary>
    private async Task<IReadOnlyList<SourceItem>> UnseenItemsAsync(
        LiveSection section, Guid sourceId, SourceSnapshot snapshot, CancellationToken cancellationToken)
    {
        var seen = section.LastSeenSnapshotOf(sourceId) is { } seenId && await snapshots.GetByIdAsync(seenId, cancellationToken) is { } before
            ? before.ItemKeys.Concat(before.Items.Select(i => i.Key)).ToHashSet(StringComparer.Ordinal)
            : [];
        return snapshot.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Key) && !seen.Contains(i.Key))
            .Select(i => new SourceItem(i.Key, i.Title, i.Url, i.PublishedAt, i.Text))
            .ToList();
    }

    /// <summary>
    /// Records items the section hasn't seen as pending; returns how many were new. Only a source the section reads now
    /// (an enabled input) records items: one swapped out meanwhile records none.
    /// </summary>
    public async Task<int> RecordItemsAsync(
        LiveSection section, Guid sourceId, IReadOnlyList<SourceItem> items, DateTime now, CancellationToken cancellationToken)
    {
        if (!section.SourceIds().Contains(sourceId))
            return 0;
        var entries = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Key) && i.Key.Length <= LiveSectionItem.MaxKeyLength)
            .Select(i => new LiveSectionItem(section.Id, sourceId, i.Key, i.Title, i.Url, i.PublishedAt, SectionItemState.Pending, now))
            .ToList();
        return await sections.AddItemsAsync(section.Id, entries, cancellationToken);
    }

    /// <summary>
    /// Marks the sections that read <paramref name="sectionId"/> after its content changed. <paramref name="depth"/> is
    /// how many hops the change that made this one had come through; dependents get one more, and none past the cap.
    /// </summary>
    public async Task<int> UpstreamChangedAsync(Guid sectionId, CancellationToken cancellationToken, int depth = 0)
    {
        if (depth + 1 > LiveSection.MaxUpstreamDepth)
        {
            logger.LogWarning("Section {SectionId} changed {Depth} hops from where the change started; not passing it on", sectionId, depth);
            return 0;
        }
        var now = time.GetUtcNow().UtcDateTime;
        var visited = new HashSet<Guid> { sectionId };
        var dependents = (await sections.ListReadingSectionAsync(sectionId, cancellationToken)).Where(s => visited.Add(s.Id)).ToList();
        await SectionWrites.SaveAsync(sections, dependents,
            dependent => dependent.MarkInputsChanged(TriggerType.UpstreamChange, now, options.Value.Debounce, depth: depth + 1), cancellationToken);
        if (dependents.Count > 0)
            logger.LogInformation("Section {SectionId} changed: {Count} dependent sections marked", sectionId, dependents.Count);
        return dependents.Count;
    }
}
