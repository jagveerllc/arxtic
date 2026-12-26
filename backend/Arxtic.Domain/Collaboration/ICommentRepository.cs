using Arxtic.Domain.Documents;
using Jagveer.Platform.Contracts;

namespace Arxtic.Domain.Collaboration;

/// <summary>The <c>threads</c> of a document's stored projection (C19.2), and when the collab service stored it.</summary>
public sealed record StoredThreads(DateTime UpdatedAt, IReadOnlyList<ProjectionThread> Threads);

public interface ICommentRepository
{
    /// <summary>The thread with its comments and their mentions, tracked for changes.</summary>
    Task<CommentThread?> GetThreadAsync(Guid threadId, CancellationToken cancellationToken = default);

    /// <summary>The thread holding the comment, with its comments and their mentions, tracked for changes.</summary>
    Task<CommentThread?> GetThreadOfCommentAsync(Guid commentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// A page of a document's threads with their comments, newest activity first (then by id), optionally of one status.
    /// </summary>
    Task<ListPage<CommentThread>> ListThreadsAsync(
        Guid documentId, CommentThreadStatus? status, string? cursor, int? limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The <c>threads</c> of the document's stored projection, or null before the collab service has stored one. A
    /// projection written before threads existed lists none.
    /// </summary>
    Task<StoredThreads?> GetStoredThreadsAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task AddThreadAsync(CommentThread thread, CancellationToken cancellationToken = default);

    /// <summary>Deletes a thread with its comments. Takes effect on save.</summary>
    void RemoveThread(CommentThread thread);

    /// <summary>Deletes a document's threads, comments and body mentions at once, for a permanent document delete.</summary>
    Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>The reactions to these comments, oldest first (at once, not on save).</summary>
    Task<IReadOnlyList<CommentReaction>> ListReactionsAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken cancellationToken = default);

    /// <summary>Adds the reaction at once; false when the person had already added it (a repeat, or two at the same moment).</summary>
    Task<bool> TryAddReactionAsync(CommentReaction reaction, CancellationToken cancellationToken = default);

    /// <summary>Removes the person's reaction at once; false when it wasn't there.</summary>
    Task<bool> RemoveReactionAsync(Guid commentId, Guid userId, string reaction, CancellationToken cancellationToken = default);

    /// <summary>Removes every reaction to a comment at once (it was deleted).</summary>
    Task RemoveReactionsAsync(Guid commentId, CancellationToken cancellationToken = default);
}

/// <summary>The user mentions of one stored projection (CONTRACTS C19.6 <c>mentions</c>).</summary>
public sealed record ProjectionMentions(Guid DocumentId, DateTime UpdatedAt, IReadOnlyList<Guid> UserIds);

/// <summary>Where <c>DocumentMentionSweep</c> got to: the last projection it read, by update time and document.</summary>
public sealed record ProjectionCursor(DateTime UpdatedAt, Guid DocumentId);

public interface IDocumentMentionRepository
{
    /// <summary>
    /// Stored projections updated after <paramref name="after"/> (in update time, then document order) and at least
    /// <paramref name="settle"/> ago, so a transaction that commits late can't be passed over; at most
    /// <paramref name="limit"/>, with the user mentions each lists (IDs that aren't UUIDs left out).
    /// </summary>
    Task<IReadOnlyList<ProjectionMentions>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default);

    /// <summary>The newest stored projection's place, where a first sweep starts (null when there are none).</summary>
    Task<ProjectionCursor?> NewestAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the document mentions the user. False when it already did (another sweep, or an earlier
    /// edit): the person was seen there before.
    /// </summary>
    Task<bool> TryAddAsync(DocumentMention mention, CancellationToken cancellationToken = default);

    /// <summary>The mention, if the document is recorded as mentioning the user.</summary>
    Task<DocumentMention?> GetAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the person told about the mention. False when someone else did first, so only one sweep notifies.
    /// </summary>
    Task<bool> TryMarkNotifiedAsync(Guid documentId, Guid userId, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>The sweep's stored place, or null before its first sweep.</summary>
    Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default);

    Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default);
}
