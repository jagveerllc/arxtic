using Arxtic.Application.Ai.Sections;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// What people rejected in a section, or outside a document's live sections, and the sources still say (CONTRACTS C11,
/// C12.3): a run, or a weekly check, doesn't suggest it again until the fact behind it changes. A fact is the text the
/// rejected edit cited. It holds while the source goes on saying it, or, for a deletion that cited removed text, while
/// the source goes on not saying it. The record is the rejected suggestions themselves; nothing else is stored.
/// </summary>
public sealed class RejectedChanges(ISuggestionRepository suggestions)
{
    /// <summary>How many of the rejected suggestions are read, newest first.</summary>
    private const int Limit = 50;

    public async Task<IReadOnlyList<RejectedEdit>> InForceAsync(
        LiveSection section, IReadOnlyList<SectionBlock> blocks, GatheredInputs inputs, CancellationToken cancellationToken)
    {
        // Entries of an Add new items section are passed over one by one instead (SectionItemState.Skipped).
        if (section.Mode == LiveSectionMode.AddItems)
            return [];
        var texts = inputs.Sources.ToDictionary(s => s.Source.Id, s => s.Prompt.Text);
        foreach (var upstream in inputs.Upstream)
            texts[upstream.Prompt.SectionId] = upstream.Prompt.Markdown;
        return await InForceAsync(section.DocumentId, section.Id, blocks, texts, cancellationToken);
    }

    /// <param name="sectionId">Null for what agents and the assistant suggested outside live sections.</param>
    /// <param name="texts">What each source and section says now, by its ID.</param>
    public async Task<IReadOnlyList<RejectedEdit>> InForceAsync(
        Guid documentId, Guid? sectionId, IReadOnlyList<SectionBlock> blocks, IReadOnlyDictionary<Guid, string> texts, CancellationToken cancellationToken)
    {
        var current = blocks.ToDictionary(b => b.Id, b => TextNormalization.NormalizeLoose(b.Markdown), StringComparer.Ordinal);

        var held = new List<RejectedEdit>();
        foreach (var suggestion in await suggestions.ListRejectedAsync(documentId, sectionId, Limit, cancellationToken))
        {
            foreach (var edit in suggestion.Edits)
            {
                // Rejected by someone, not only closed with a suggestion a newer run replaced.
                if (edit.Status != SuggestionEditStatus.Rejected || !PatchOps.TryParse(edit.Op, out var op) ||
                    !(edit.Blocks.Count == 0 ? suggestion.Status == SuggestionStatus.Rejected : edit.Blocks.Any(b => suggestion.RejectedBlocks.Contains(b))))
                    continue;
                // Its block is gone, or someone wrote the change in themselves: there is nothing left to hold back.
                if (op is PatchOp.Replace or PatchOp.Delete &&
                    (!current.TryGetValue(edit.Block, out var text) || text == TextNormalization.NormalizeLoose(edit.Markdown ?? "")))
                    continue;
                var facts = edit.Citations.Where(c => c is { Verified: true, Disagrees: false } && (c.SourceId ?? c.SectionId) is not null)
                    .Select(c => (Input: (c.SourceId ?? c.SectionId)!.Value, c.Quote, c.InText)).ToList();
                if (facts.All(f => texts.TryGetValue(f.Input, out var says) && CitationInputs.Says(says, f.Quote) == f.InText))
                    held.Add(new RejectedEdit(edit.Block, op, edit.Markdown, facts.Select(f => (f.Input, f.Quote)).ToList(), suggestion.RejectReason));
            }
        }
        return held;
    }
}
