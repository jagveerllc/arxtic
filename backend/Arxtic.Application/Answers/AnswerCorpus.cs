using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Projects;

namespace Arxtic.Application.Answers;

/// <summary>
/// What Ask your workspace reads (C49.2): the workspace's search, by words and by meaning, and the documents. The eval
/// answers from its fixtures instead.
/// </summary>
public interface IAnswerCorpus
{
    /// <summary>The scope's documents matching every term, best first.</summary>
    Task<IReadOnlyList<SearchMatch>> SearchAsync(SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken);

    /// <summary>The scope's documents that say something like the question, the closest first; none while that is off.</summary>
    Task<IReadOnlyList<RelatedDocument>> RelatedAsync(SearchScope scope, string question, int limit, CancellationToken cancellationToken);

    /// <summary>The document's blocks, or null when it can't be read now (trashed, deleted, never projected).</summary>
    Task<DocumentText?> ReadAsync(SearchMatch match, CancellationToken cancellationToken);

    /// <summary>The workspace's project names by ID.</summary>
    Task<IReadOnlyDictionary<Guid, string>> ProjectNamesAsync(Guid workspaceId, CancellationToken cancellationToken);
}

/// <summary>The workspace's documents.</summary>
public sealed class WorkspaceAnswerCorpus(
    IDocumentSearch search, RelatedDocuments related, DocumentReader reader, IProjectRepository projects) : IAnswerCorpus
{
    public Task<IReadOnlyList<SearchMatch>> SearchAsync(SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken) =>
        search.SearchAsync(scope, terms, limit, cancellationToken);

    public Task<IReadOnlyList<RelatedDocument>> RelatedAsync(SearchScope scope, string question, int limit, CancellationToken cancellationToken) =>
        related.FindAsync(scope, question, limit, cancellationToken);

    public Task<DocumentText?> ReadAsync(SearchMatch match, CancellationToken cancellationToken) => reader.ReadAsync(match.DocumentId, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, string>> ProjectNamesAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        (await projects.ListByWorkspaceAsync(workspaceId, cancellationToken)).ToDictionary(p => p.Id, p => p.Name);
}
