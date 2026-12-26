using Arxtic.Application.Authorization;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// What narrows a search (the query string of <c>GET search</c>, C12): one project, the person who edited a document last,
/// when that was, and whether changes wait in it that the caller may decide on.
/// </summary>
public sealed record SearchFilters(Guid? ProjectId = null, Guid? EditedBy = null, DateTime? EditedAfter = null, bool? Waiting = null);

/// <summary>What a search found; <see cref="Corrected"/> is what was searched for instead, when the words asked for found nothing.</summary>
public sealed record FoundDocuments(IReadOnlyList<SearchMatch> Matches, string? Corrected);

/// <summary>Search as people use it: within what they may read, and forgiving about spelling.</summary>
public sealed class DocumentFinder(
    DocumentShareGrants shares, ISuggestionRepository suggestions, IDocumentSearch search, RelatedDocuments related, DocumentReader reader)
{
    /// <summary>A shorter word is a few letters from too many others.</summary>
    private const int MinCorrectedLength = 4;

    public const int MaxRelated = 10;

    /// <summary>A document that much further from the query than the closest one is about something else.</summary>
    private const double CloseToBest = 0.07;

    private const int ExcerptLength = 200;

    public async Task<SearchScope> ScopeAsync(WorkspaceCaller caller, SearchFilters filters, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<Guid>? waiting = null;
        if (filters.Waiting is true)
            waiting = caller.Role.Allows(WorkspacePermission.EditContent)
                ? await suggestions.ListWaitingDocumentsAsync(
                    caller.Workspace.Id, await shares.HiddenFromAsync(caller, cancellationToken, toEdit: true), cancellationToken)
                : [];
        return new SearchScope(caller.Workspace.Id, filters.ProjectId, await shares.HiddenFromAsync(caller, cancellationToken))
        {
            EditedBy = filters.EditedBy,
            EditedAfter = filters.EditedAfter?.ToUniversalTime(),
            Only = waiting,
            Reader = caller.User.Id
        };
    }

    /// <summary>
    /// The documents with every word of <paramref name="query"/>. When there are none, each word that is in no document
    /// gives way to the one spelled most like it, and it looks once more.
    /// </summary>
    public async Task<FoundDocuments> FindAsync(SearchScope scope, string query, int limit, CancellationToken cancellationToken)
    {
        var terms = SearchTerms.Parse(query);
        if (terms.IsEmpty)
            return new FoundDocuments([], null);
        var matches = await search.SearchAsync(scope, terms, limit, cancellationToken);
        if (matches.Count > 0)
            return new FoundDocuments(matches, null);

        var closest = await search.ClosestWordsAsync(
            scope, terms.Words.Where(Correctable).Select(w => w.ToLowerInvariant()).ToList(), cancellationToken);
        var corrected = new SearchTerms(terms.Words
            .Select(w => closest.GetValueOrDefault(w.ToLowerInvariant()) is { } known && !known.Equals(w, StringComparison.OrdinalIgnoreCase) ? known : w)
            .ToList());
        if (corrected.Words.SequenceEqual(terms.Words))
            return new FoundDocuments([], null);
        matches = await search.SearchAsync(scope, corrected, limit, cancellationToken);
        return new FoundDocuments(matches, matches.Count > 0 ? string.Join(' ', corrected.Words) : null);
    }

    /// <summary>
    /// The documents that say something like <paramref name="query"/>, whatever their words, each with the beginning of
    /// the passage that does: the closest first, and only those about as close as that one.
    /// </summary>
    public async Task<IReadOnlyList<SearchMatch>> FindRelatedAsync(SearchScope scope, string query, CancellationToken cancellationToken)
    {
        var found = await related.FindAsync(scope, query, MaxRelated, cancellationToken);
        var matches = new List<SearchMatch>();
        foreach (var (match, passages) in found.TakeWhile(d => d.Passages[0].Score >= found[0].Passages[0].Score - CloseToBest))
        {
            var document = await reader.ReadAsync(match.DocumentId, cancellationToken);
            var says = string.Join(' ', document?.Blocks.Where(b => passages[0].Blocks.Contains(b.Id)).Select(b => b.Text) ?? []);
            matches.Add(match with { Headline = says.Length > ExcerptLength ? TextCut.Prefix(says, ExcerptLength) + "…" : says });
        }
        return matches;
    }

    /// <summary>Only words: another number or name with digits is another thing, not a typo.</summary>
    private static bool Correctable(string word) => word.Length >= MinCorrectedLength && word.All(c => char.IsLetter(c) || c is '-' or '\'' or '’');
}
