using Jagveer.Platform.Contracts;

namespace Arxtic.Domain.Documents;

/// <summary>Which documents <see cref="IDocumentRepository.ListAsync"/> returns.</summary>
/// <param name="WorkspaceId">The workspace to list.</param>
/// <param name="ProjectId">Only this project's documents, when set.</param>
/// <param name="TitleContains">Only titles containing this text (case-insensitive), when set.</param>
/// <param name="Trashed">The trash (true) or everything else (false).</param>
/// <param name="Hidden">Never these: the restricted documents the reader has no access to. Empty for a list nobody reads.</param>
/// <param name="Limit">Only the first this many, in the list's order; all when null.</param>
/// <param name="Ids">Only these documents, when set.</param>
public sealed record DocumentListQuery(
    Guid WorkspaceId,
    Guid? ProjectId,
    string? TitleContains,
    bool Trashed,
    IReadOnlyCollection<Guid> Hidden,
    int? Limit = null,
    IReadOnlyCollection<Guid>? Ids = null);

/// <summary>What a list shows about a document's content, from its projection.</summary>
public sealed record DocumentContentSummary(Guid DocumentId, int LiveSectionCount, int WordCount);

public interface IDocumentRepository
{
    Task<Document?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The documents with these ids that exist, trashed ones included, untracked.</summary>
    Task<IReadOnlyList<Document>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>Matching documents, most recently edited first: <c>COALESCE(last_edited_at, updated_at)</c> descending.</summary>
    Task<IReadOnlyList<Document>> ListAsync(DocumentListQuery query, CancellationToken cancellationToken = default);

    /// <summary>The same list, a page at a time; the query's own limit doesn't count.</summary>
    Task<ListPage<Document>> ListPageAsync(
        DocumentListQuery query, string? cursor, int? limit, CancellationToken cancellationToken = default);

    /// <summary>Content summaries of the documents that have a projection, by document id.</summary>
    Task<IReadOnlyDictionary<Guid, DocumentContentSummary>> GetContentSummariesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored projection, or null before the collab service has written one. Entries with IDs that aren't UUIDs
    /// are skipped and logged (<see cref="Projection.Skipped"/>).
    /// </summary>
    /// <exception cref="FormatException">The stored JSON isn't a projection this version understands.</exception>
    Task<Projection?> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The stored projection's <c>state_hash</c>, or null before the collab service has written one.</summary>
    Task<string?> GetStateHashAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task AddAsync(Document document, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the document for good, with its state, projection, versions and files. Takes effect on
    /// <see cref="SaveChangesAsync"/>.
    /// </summary>
    Task DeleteAsync(Document document, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks and applies a header edit to the latest document while holding its row lock.</summary>
    Task UpdateHeaderAsync(Document document, Action edit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claim one old or stalled deletion, marking it as purging and renewing its lease.
    /// </summary>
    Task<Guid?> ClaimPurgeDueAsync(
        DateTime now, DateTime trashedBefore, DateTime claimedBefore, CancellationToken cancellationToken = default);
}
