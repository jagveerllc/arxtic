using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// What a person resolving a suggestion means for section runs: the sections it is in were reviewed, so their deletion
/// ledgers start again (C25.3), and so does the document's when it touched blocks outside live sections; and when it
/// wasn't a section run's own, sections whose change waited for other authors' suggestions run again once none is left
/// in their blocks (C20.5).
/// </summary>
public sealed class SectionReviews(DeletionLedger ledger, PeopleSuggestionWaits waits)
{
    /// <param name="blocks">The blocks the person accepted or rejected.</param>
    /// <param name="after">The document after the resolve.</param>
    /// <param name="before">The document before it, when the caller read it.</param>
    /// <param name="byPerson">False for an agent's resolve (the tool layer): it isn't a review, so no ledger starts again.</param>
    public async Task ResolvedAsync(
        Suggestion suggestion, IReadOnlyCollection<string> blocks, Projection after, Projection? before, CancellationToken cancellationToken,
        bool byPerson = true)
    {
        if (byPerson)
        {
            IReadOnlyCollection<Guid> reviewed = suggestion.SectionId is { } sectionId ? [sectionId] : SectionsOf(blocks, after, before);
            await ledger.ResetAsync(reviewed, cancellationToken);
            if (suggestion.SectionId is null && blocks.Any(b => !InSection(b, after, before)))
                await ledger.ResetDocumentAsync(suggestion.DocumentId, cancellationToken);
        }
        if (suggestion.AuthorKind != SuggestionAuthorKind.Section)
            await waits.ReleaseAsync(suggestion.DocumentId, after, cancellationToken);
    }

    /// <summary>A suggestion of another author left the document without a person resolving it (its text was deleted).</summary>
    public async Task SettledAsync(Suggestion suggestion, Projection? stored, CancellationToken cancellationToken)
    {
        if (suggestion.AuthorKind != SuggestionAuthorKind.Section && stored is not null)
            await waits.ReleaseAsync(suggestion.DocumentId, stored, cancellationToken);
    }

    /// <summary>Whether a live section holds <paramref name="block"/>, after or before the change.</summary>
    private static bool InSection(string block, params Projection?[] projections) =>
        projections.OfType<Projection>().Any(p =>
            p.Blocks.Any(b => b.Id == block && b.SectionId is not null) || p.Sections.Any(s => s.Blocks.Contains(block)));

    /// <summary>The live sections holding any of <paramref name="blocks"/>, after or before the change.</summary>
    private static List<Guid> SectionsOf(IReadOnlyCollection<string> blocks, params Projection?[] projections) =>
        projections.OfType<Projection>()
            .SelectMany(p => p.Blocks.Where(b => b.SectionId is not null && blocks.Contains(b.Id)).Select(b => b.SectionId!.Value)
                .Concat(p.Sections.Where(s => s.Blocks.Any(blocks.Contains)).Select(s => s.SectionId)))
            .Distinct()
            .ToList();
}
