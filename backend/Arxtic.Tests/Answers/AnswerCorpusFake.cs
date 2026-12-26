using Arxtic.Application.Answers;
using Arxtic.Application.Documents.Search;

namespace Arxtic.Tests.Answers;

/// <summary>
/// An in-memory workspace for Ask your workspace's retrieval: search as PostgreSQL's <c>simple</c> configuration reads
/// it (lower-case words; every term in the title or text, the last also as a prefix; title matches first), and the
/// documents' blocks. Records every search.
/// </summary>
public sealed class AnswerCorpusFake : IAnswerCorpus
{
    public static readonly Guid Project = new("00000000-0000-4000-b000-000000000001");
    public static readonly Guid OtherProject = new("00000000-0000-4000-b000-000000000002");

    private readonly List<(DocumentText Document, bool Trashed)> _documents = [];

    public List<(Guid? ProjectId, IReadOnlyList<string> Words)> Searches { get; } = [];

    /// <summary>Adds a document, one block per Markdown string (a <c>#</c> line is a heading).</summary>
    public DocumentText Add(string title, IEnumerable<string> blocks, Guid? project = null, DateTime? edited = null, bool trashed = false)
    {
        var id = Guid.NewGuid();
        var list = blocks.Select((markdown, i) => new TextBlock($"{id:N}-{i}", markdown.StartsWith('#') ? "heading" : "paragraph", markdown,
            markdown.TrimStart('#', ' '))).ToList();
        var document = new DocumentText(id, project ?? Project, title, edited ?? new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), list);
        _documents.Add((document, trashed));
        return document;
    }

    public Task<IReadOnlyList<SearchMatch>> SearchAsync(SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken)
    {
        Searches.Add((scope.ProjectId, terms.Words));
        var hits = new List<(SearchMatch Match, int TitleHits)>();
        foreach (var (document, trashed) in _documents)
        {
            if (trashed || scope.Hidden.Contains(document.Id) || (scope.ProjectId is { } p && document.ProjectId != p))
                continue;
            var title = Words(document.Title);
            var text = Words(string.Join("\n", document.Blocks.Select(b => b.Text)));
            var titleHits = 0;
            var all = true;
            for (var i = 0; i < terms.Words.Count; i++)
            {
                var term = terms.Words[i].ToLowerInvariant();
                var prefix = i == terms.Words.Count - 1;
                bool Matches(string w) => prefix ? w.StartsWith(term, StringComparison.Ordinal) : w == term;
                var inTitle = title.Any(Matches);
                titleHits += inTitle ? 1 : 0;
                if (!inTitle && !text.Any(Matches))
                {
                    all = false;
                    break;
                }
            }
            if (all)
                hits.Add((new SearchMatch(document.Id, document.ProjectId, document.Title, "", document.EditedAt), titleHits));
        }
        IReadOnlyList<SearchMatch> result = hits.OrderByDescending(h => h.TitleHits).ThenByDescending(h => h.Match.UpdatedAt)
            .Select(h => h.Match).Take(limit).ToList();
        return Task.FromResult(result);
    }

    /// <summary>What documents say something like the question, set by the test: each block with how close it is.</summary>
    public List<(DocumentText Document, int Block, double Score)> Related { get; } = [];

    public Task<IReadOnlyList<RelatedDocument>> RelatedAsync(SearchScope scope, string question, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RelatedDocument>>(Related.GroupBy(r => r.Document).Select(g => new RelatedDocument(
            new SearchMatch(g.Key.Id, g.Key.ProjectId, g.Key.Title, "", g.Key.EditedAt),
            g.Select(r => new PassageMatch(g.Key.Id, [g.Key.Blocks[r.Block].Id], r.Score)).ToList())).Take(limit).ToList());

    public Task<DocumentText?> ReadAsync(SearchMatch match, CancellationToken cancellationToken) =>
        Task.FromResult(_documents.Where(d => !d.Trashed).Select(d => d.Document).FirstOrDefault(d => d.Id == match.DocumentId));

    public Task<IReadOnlyDictionary<Guid, string>> ProjectNamesAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string> { [Project] = "Handbook", [OtherProject] = "Sales" });

    private static List<string> Words(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).ToList();
}
