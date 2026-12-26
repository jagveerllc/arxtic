using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// People's words win (CONTRACTS C20.5 rule 3). A section run whose edits all met blocks held by pending suggestions
/// that aren't its section's own (a person's, the assistant's, an agent's) ends Skipped and holds its change
/// (<see cref="LiveSection.HoldPendingInputs"/>); once the section's blocks hold none of them any more, the section is
/// marked inputs-changed once (<see cref="ReleaseAsync"/>), as the Ask-first Add new items rule does, and runs at its
/// rhythm. A pending ID with no suggestion behind it (a mark nothing recorded) counts as someone else's too: it blocks
/// patches the same way.
/// </summary>
public sealed class PeopleSuggestionWaits(
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<PeopleSuggestionWaits> logger)
{
    /// <summary>
    /// The pending suggestions on <paramref name="blocks"/> that aren't <paramref name="sectionId"/>'s own runs', as
    /// the document shows them.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> BlockersAsync(
        Guid sectionId, Projection projection, IEnumerable<string> blocks, CancellationToken cancellationToken)
    {
        var wanted = blocks.ToHashSet(StringComparer.Ordinal);
        var held = projection.Blocks.Where(b => wanted.Contains(b.Id)).SelectMany(b => b.PendingSuggestionIds).Distinct().ToList();
        var blockers = new List<Guid>();
        foreach (var id in held)
        {
            if (await suggestions.GetByIdAsync(id, cancellationToken) is not { AuthorKind: SuggestionAuthorKind.Section } own || own.SectionId != sectionId)
                blockers.Add(id);
        }
        return blockers;
    }

    /// <summary>
    /// A suggestion of the document was resolved or settled: each of its sections whose change waits for people, and
    /// whose blocks no longer hold anyone else's pending suggestion in <paramref name="projection"/>, is marked
    /// inputs-changed once. Never throws for one section: the resolve it follows has already happened.
    /// </summary>
    public async Task ReleaseAsync(Guid documentId, Projection projection, CancellationToken cancellationToken)
    {
        var waiting = (await sections.ListByDocumentAsync(documentId, cancellationToken)).Where(s => s.WaitingForPeople).ToList();
        if (waiting.Count == 0)
            return;
        var free = new List<LiveSection>();
        foreach (var section in waiting)
        {
            var blocks = projection.BlocksOf(section.Id).Select(b => b.Id);
            if ((await BlockersAsync(section.Id, projection, blocks, cancellationToken)).Count == 0)
                free.Add(section);
        }
        if (free.Count == 0)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            await SectionWrites.SaveAsync(sections, free, s =>
            {
                if (s.WaitingForPeople)
                    s.MarkInputsChanged(TriggerType.SourceChange, now, options.Value.Debounce);
            }, cancellationToken);
            foreach (var section in free)
                logger.LogInformation("Live section {SectionId} no longer waits for people's suggestions; it runs again", section.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't mark the live sections of document {DocumentId} that waited for people's suggestions", documentId);
        }
    }

    /// <summary>The run's message: how many suggestions it waits for.</summary>
    public static string Message(int count) => count == 1
        ? "Waiting for 1 suggestion in this section to be reviewed."
        : $"Waiting for {count} suggestions in this section to be reviewed.";
}
