namespace Arxtic.Domain.Documents;

/// <summary>
/// A person's own document lists (CONTRACTS C12.1): the documents they starred and those they opened last. Lists leave
/// out documents in the trash; whether the person may still see them is the caller's check.
/// </summary>
public interface IPersonalDocumentRepository
{
    /// <summary>
    /// Stars the document for the person, at once (not on save). Starring it again keeps the first time; false then.
    /// </summary>
    Task<bool> StarAsync(DocumentStar star, CancellationToken cancellationToken = default);

    /// <summary>Removes the person's star, at once. False when there was none.</summary>
    Task<bool> UnstarAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>How many documents the person starred in the workspace, those in the trash included.</summary>
    Task<int> CountStarsAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>When the person starred the document, or null when they haven't.</summary>
    Task<DateTime?> StarredAtAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The person's starred documents of the workspace outside the trash, most recently starred first.</summary>
    Task<IReadOnlyList<Document>> ListStarredAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the person opened the document now, at once: its visit moves forward (never back), and their
    /// visits in the workspace beyond the <see cref="DocumentVisit.KeptPerWorkspace"/> latest are dropped.
    /// </summary>
    Task RecordVisitAsync(DocumentVisit visit, CancellationToken cancellationToken = default);

    /// <summary>The documents of the workspace the person opened last, outside the trash, the latest first.</summary>
    Task<IReadOnlyList<Document>> ListRecentAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default);

    /// <summary>Deletes everything the person has here (stars and visits, in every workspace), at once.</summary>
    Task<int> DeleteForUserAsync(Guid userId, CancellationToken cancellationToken = default);
}
