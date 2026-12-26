using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// The entries a run writes. <see cref="WaitingBefore"/> counts those that waited when it chose, and
/// <see cref="Fresh"/> how many of the chosen ones were waiting (not carried over from its own suggestion).
/// </summary>
public sealed record ChosenEntries(IReadOnlyList<LiveSectionItem> Items, int WaitingBefore)
{
    public int Fresh { get; } = Items.Count(i => i.State == SectionItemState.Pending);
}

/// <summary>Which entries an Add new items section writes, and how it writes them without a model (CONTRACTS C11, C14).</summary>
public sealed class SectionEntries(ILiveSectionRepository sections, ISuggestionRepository suggestions, TimeProvider time)
{
    /// <summary>A section's first run writes at most this many entries; older ones are passed over.</summary>
    public const int FirstFillItems = 10;

    /// <summary>The most entries one later run writes; the rest wait for the next run.</summary>
    public const int MaxItemsPerRun = 25;

    /// <summary>
    /// The section's Pending entries plus those its own pending suggestion holds: the run supersedes that suggestion, so
    /// its entries are carried forward, never lost. Newest first, at most <see cref="MaxItemsPerRun"/>. A first fill (or
    /// a section that only holds its placeholder) writes the newest <see cref="FirstFillItems"/> of its starting
    /// snapshots and passes over the rest, whether its sources are new or not. Only entries a patch writes are marked
    /// Added.
    /// </summary>
    public async Task<ChosenEntries> ChooseAsync(LiveSection section, GatheredInputs inputs, bool firstFill, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (firstFill)
            await RecordStartingAsync(section, inputs, now, cancellationToken);

        var current = section.SourceIds().ToHashSet();
        var known = await sections.ListItemsAsync(section.Id, null, cancellationToken);
        var pending = known.Where(i => i.State == SectionItemState.Pending).ToList();
        var waiting = pending.Where(i => current.Contains(i.SourceId)).ToList();
        // An entry of a source the section no longer reads isn't written.
        foreach (var dropped in pending.Except(waiting))
            dropped.MarkSkipped(now);
        var ownPending = (await suggestions.ListPendingBySectionAsync(section.Id, cancellationToken)).Select(s => s.Id).ToHashSet();
        var carried = known.Where(i => i.State == SectionItemState.Added && i.SuggestionId is { } id && ownPending.Contains(id) && current.Contains(i.SourceId));
        var chosen = waiting.Concat(carried).OrderByDescending(BuiltInEntries.When).ThenBy(i => i.ItemKey, StringComparer.Ordinal)
            .Take(firstFill ? FirstFillItems : MaxItemsPerRun).ToList();
        if (firstFill)
        {
            foreach (var older in waiting.Except(chosen))
                older.MarkSkipped(now);
        }
        return new ChosenEntries(chosen, waiting.Count);
    }

    /// <summary>How many entries wait to be written, from sources the section reads now.</summary>
    public async Task<int> WaitingAsync(LiveSection section, CancellationToken cancellationToken)
    {
        var current = section.SourceIds().ToHashSet();
        return (await sections.ListItemsAsync(section.Id, SectionItemState.Pending, cancellationToken)).Count(i => current.Contains(i.SourceId));
    }

    /// <summary>
    /// The edit that writes <paramref name="items"/> in the built-in format: it replaces a placeholder, and goes below a
    /// leading heading, the section's title (C8).
    /// </summary>
    public static PlannedEdit Edit(LiveSection section, IReadOnlyList<SectionBlock> blocks, GatheredInputs inputs, IReadOnlyList<LiveSectionItem> items)
    {
        var markdown = BuiltInEntries.Markdown(items, section.AddPosition);
        CollabPatchEdit edit;
        if (BuiltInEntries.IsPlaceholder(blocks, section.Title))
        {
            var held = SectionLayout.Content(blocks, section.Title).First(SectionLayout.IsPlaceholder);
            edit = new CollabPatchEdit("replace", held.Id, markdown, held.Hash);
        }
        else
        {
            var (op, anchor) = SectionLayout.InsertPoint(blocks, section.Title, section.AddPosition == AddPosition.Top);
            edit = new CollabPatchEdit(op, anchor.Id, markdown);
        }
        var sources = inputs.Sources.ToDictionary(s => s.Source.Id);
        var citations = items.Select(i =>
        {
            var source = sources.GetValueOrDefault(i.SourceId);
            return new SuggestionCitation(
                i.SourceId, source?.Snapshot.Id, null, source?.Source.Name ?? "Source", i.Title ?? i.ItemKey, i.Url, i.PublishedAt, Verified: true);
        }).ToList();
        return new PlannedEdit(edit, new SuggestionEditDraft(edit.Block, edit.Op, markdown, SuggestionEditVerdict.Ok, [], citations),
            section.Changes == ChangesMode.ApplyAutomatically);
    }

    /// <summary>The starting snapshots' entries: what the first fill chooses from.</summary>
    private async Task RecordStartingAsync(LiveSection section, GatheredInputs inputs, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var source in inputs.Sources)
        {
            var described = source.Snapshot.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.Key) && i.Key.Length <= LiveSectionItem.MaxKeyLength)
                .Select(i => new LiveSectionItem(section.Id, source.Source.Id, i.Key, i.Title, i.Url, i.PublishedAt, SectionItemState.Pending, now))
                .ToList();
            await sections.AddItemsAsync(section.Id, described, cancellationToken);
            var listedOnly = source.Snapshot.ItemKeys
                .Where(key => key.Length <= LiveSectionItem.MaxKeyLength && described.All(d => d.ItemKey != key))
                .Select(key => new LiveSectionItem(section.Id, source.Source.Id, key, null, null, null, SectionItemState.Skipped, now))
                .ToList();
            await sections.AddItemsAsync(section.Id, listedOnly, cancellationToken);
        }
    }
}
