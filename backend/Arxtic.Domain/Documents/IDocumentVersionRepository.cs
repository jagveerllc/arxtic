namespace Arxtic.Domain.Documents;

/// <summary>History shown to tools, without editors, state or content.</summary>
public sealed record DocumentVersionSummary(Guid VersionId, int Number, DateTime CreatedAt, DocumentVersionReason Reason, string? Name);

/// <summary>A version without its state and content, for lists.</summary>
public sealed record DocumentVersionInfo(
    Guid Id,
    Guid DocumentId,
    int Number,
    DocumentVersionReason Reason,
    string? Name,
    string? Summary,
    IReadOnlyList<Guid> EditorUserIds,
    Guid? SuggestionId,
    DateTime CreatedAt);

/// <summary>A version's content: the document JSON and the accepted Markdown.</summary>
public sealed record DocumentVersionContent(DocumentVersionInfo Version, string ContentJson, string Markdown);

/// <summary>Reads the versions the collab service records.</summary>
public interface IDocumentVersionRepository
{
    /// <summary>The document's versions, newest first.</summary>
    Task<IReadOnlyList<DocumentVersionInfo>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentVersionSummary>> ListSummariesAsync(
        Guid documentId, int? beforeNumber, int limit, CancellationToken cancellationToken = default);

    /// <summary>The document's weekly reports (CONTRACTS C12.4), newest first.</summary>
    Task<IReadOnlyList<DocumentVersionInfo>> ListReportsAsync(Guid documentId, int limit, CancellationToken cancellationToken = default);

    /// <summary>One version of the document (null when it is another document's).</summary>
    Task<DocumentVersionInfo?> GetAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>One version of the document with its content.</summary>
    Task<DocumentVersionContent?> GetContentAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes versions created before <paramref name="createdBefore"/> that have no name and aren't among their
    /// document's latest <paramref name="keepLatest"/>; how many.
    /// </summary>
    Task<int> PruneAsync(DateTime createdBefore, int keepLatest, CancellationToken cancellationToken = default);
}
