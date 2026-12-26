using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// PostgreSQL full-text search (<c>simple</c> configuration, as the collab service builds <c>search_vector</c>, with
/// <c>&lt;</c> and <c>&gt;</c> made spaces on both sides: <see cref="SearchTerms.Searchable"/>). A
/// document's vector is its title (weight A) and its text (weight D) together; it matches when every term is in
/// one or the other, and ranks by <c>ts_rank</c>, so title hits come first. The workspace filter comes first (the
/// combined vector can't use the GIN index on <c>search_vector</c>, but a workspace's documents are few). Each
/// document's vector is built once (the <c>LATERAL … OFFSET 0</c> keeps the planner from building it again for the
/// rank, which halved the time of a common word over 10,000 documents). Only the page of results gets a
/// <c>ts_headline</c>. Words are compared by their spelling with <c>fuzzystrmatch</c>, one of PostgreSQL's own
/// extensions.
/// </summary>
public sealed class DocumentSearch(DocumentsDbContext db) : IDocumentSearch
{
    public async Task<IReadOnlyList<SearchMatch>> SearchAsync(
        SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken = default)
    {
        if (terms.IsEmpty)
            return [];

        var tsQuery = terms.ToTsQuery();
        var options = SearchSnippet.HeadlineOptions;
        var ids = await IdsAsync(scope, cancellationToken);
        var rows = await db.Database.SqlQuery<Row>($"""
            WITH q AS (SELECT to_tsquery('simple', {tsQuery}) AS query),
            docs AS (
                SELECT d.id, d.project_id, d.title, COALESCE(d.last_edited_at, d.updated_at) AS edited, v.vector
                FROM documents d
                LEFT JOIN document_projections p ON p.document_id = d.id
                CROSS JOIN LATERAL (
                    SELECT setweight(to_tsvector('simple', translate(d.title, '<>', '  ')), 'A')
                           || setweight(COALESCE(p.search_vector, ''::tsvector), 'D') AS vector
                    OFFSET 0) v
                WHERE d.id = ANY ({ids})
            ),
            hits AS (
                SELECT docs.id, docs.project_id, docs.title, docs.edited, ts_rank(docs.vector, q.query) AS rank
                FROM docs CROSS JOIN q
                WHERE docs.vector @@ q.query
                ORDER BY rank DESC, edited DESC, docs.id
                LIMIT {limit}
            )
            SELECT h.id AS "DocumentId", h.project_id AS "ProjectId", h.title AS "Title", h.edited AS "UpdatedAt",
                   COALESCE(ts_headline('simple', translate(p.plain_text, '<>', '  '), q.query, {options}), '') AS "Headline", h.rank AS "Rank"
            FROM hits h
            LEFT JOIN document_projections p ON p.document_id = h.id
            CROSS JOIN q
            ORDER BY h.rank DESC, h.edited DESC, h.id
            """).ToListAsync(cancellationToken);

        return rows.Select(r => new SearchMatch(r.DocumentId, r.ProjectId, r.Title, r.Headline, r.UpdatedAt)).ToList();
    }

    /// <summary>The longest word whose spelling is compared, in letters.</summary>
    private const int MaxWordLength = 40;

    // Only suggestions use this sample. A normal search still covers every visible document.
    private const int MaxSpellingDocuments = 500;
    private const int MaxLexemes = 25_000;

    public async Task<IReadOnlyDictionary<string, string>> ClosestWordsAsync(
        SearchScope scope, IReadOnlyCollection<string> words, CancellationToken cancellationToken = default)
    {
        var asked = words.Where(w => w.Length <= MaxWordLength).Distinct().Take(SearchTerms.MaxWords).ToArray();
        if (asked.Length == 0)
            return new Dictionary<string, string>();
        var ids = await db.Documents.In(scope).OrderByDescending(d => d.UpdatedAt).ThenBy(d => d.Id)
            .Take(MaxSpellingDocuments).Select(d => d.Id).ToArrayAsync(cancellationToken);
        var rows = await db.Database.SqlQuery<Spelling>($"""
            WITH sample AS MATERIALIZED (
                SELECT t.lexeme AS word
                FROM documents d
                LEFT JOIN document_projections p ON p.document_id = d.id
                CROSS JOIN LATERAL unnest(
                    to_tsvector('simple', translate(d.title, '<>', '  ')) || COALESCE(p.search_vector, ''::tsvector)) t
                WHERE d.id = ANY ({ids})
                LIMIT {MaxLexemes}
            ), known AS MATERIALIZED (
                SELECT word, COUNT(*) AS documents
                FROM sample
                WHERE length(word) <= {MaxWordLength} AND word !~ '[0-9]'
                GROUP BY word
            )
            SELECT asked.word AS "Word", closest.word AS "Closest"
            FROM (SELECT word, CASE WHEN length(word) <= 5 THEN 1 ELSE 2 END AS apart FROM unnest({asked}) AS word) asked
            CROSS JOIN LATERAL (
                SELECT known.word
                FROM known
                WHERE length(known.word) BETWEEN length(asked.word) - asked.apart AND length(asked.word) + asked.apart
                  AND levenshtein_less_equal(known.word, asked.word, asked.apart) <= asked.apart
                ORDER BY levenshtein(known.word, asked.word), known.documents DESC, known.word
                LIMIT 1) closest
            """).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Word, r => r.Closest);
    }

    private Task<Guid[]> IdsAsync(SearchScope scope, CancellationToken cancellationToken) =>
        db.Documents.In(scope).Select(d => d.Id).ToArrayAsync(cancellationToken);

    private sealed class Spelling
    {
        public string Word { get; init; } = string.Empty;
        public string Closest { get; init; } = string.Empty;
    }

    private sealed class Row
    {
        public Guid DocumentId { get; init; }
        public Guid ProjectId { get; init; }
        public string Title { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public string Headline { get; init; } = string.Empty;
        public float Rank { get; init; }
    }
}

internal static class SearchScopeQuery
{
    /// <summary>The documents a search with this scope may show.</summary>
    public static IQueryable<Document> In(this IQueryable<Document> documents, SearchScope scope)
    {
        documents = documents.Where(d => d.WorkspaceId == scope.WorkspaceId && d.DeletedAt == null && !scope.Hidden.Contains(d.Id));
        if (scope.ProjectId is { } project)
            documents = documents.Where(d => d.ProjectId == project);
        if (scope.EditedBy is { } person)
            documents = documents.Where(d => d.LastEditedByUserId == person);
        if (scope.EditedAfter is { } after)
            documents = documents.Where(d => (d.LastEditedAt ?? d.UpdatedAt) >= after);
        if (scope.Only is { } only)
            documents = documents.Where(d => only.Contains(d.Id));
        return documents;
    }
}
