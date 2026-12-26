namespace Arxtic.Domain.Documents;

/// <summary>
/// Documents' shares and links (CONTRACTS C16.2). Changes take effect on <see cref="SaveChangesAsync"/>; changes that
/// could pass the workspace's guest limit, or race for a document's one live link, run inside
/// <see cref="ExecuteLockedAsync"/>.
/// </summary>
public interface IDocumentSharingRepository
{
    Task<DocumentShare?> GetShareAsync(Guid shareId, CancellationToken cancellationToken = default);

    /// <summary>The person's Direct or Link share on the document, or null.</summary>
    Task<DocumentShare?> GetShareAsync(Guid documentId, Guid userId, ShareSource source, CancellationToken cancellationToken = default);

    /// <summary>Every share of the document, oldest first.</summary>
    Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The person's shares on the document (a Direct one, a Link one, or both).</summary>
    Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>The person's shares on every document, newest first.</summary>
    Task<IReadOnlyList<DocumentShare>> ListSharesForUserAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>The Group shares held for a group share (CONTRACTS C16.8), one per member of the group.</summary>
    Task<IReadOnlyList<DocumentShare>> ListSharesByGroupShareAsync(Guid groupShareId, CancellationToken cancellationToken = default);

    /// <summary>The Group shares held for any of these group shares.</summary>
    Task<IReadOnlyList<DocumentShare>> ListSharesByGroupSharesAsync(IReadOnlyCollection<Guid> groupShareIds, CancellationToken cancellationToken = default);

    /// <summary>The people holding a share that came from the link.</summary>
    Task<IReadOnlyList<Guid>> ListUserIdsByLinkAsync(Guid linkId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The people with an active share on a document of the workspace: a Direct or Group share, or a Link share whose
    /// link is current (Signed, not revoked, not expired at <paramref name="now"/>). Guests are those of them who
    /// aren't members.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListActiveShareUserIdsAsync(Guid workspaceId, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>
    /// The workspace's restricted documents on which the person has no active share, or with <paramref name="toEdit"/> none
    /// that grants Edit within their workspace role.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> ListRestrictedWithoutShareAsync(
        Guid workspaceId, Guid userId, bool toEdit, bool canEdit, DateTime now, CancellationToken cancellationToken = default);

    Task AddShareAsync(DocumentShare share, CancellationToken cancellationToken = default);

    void RemoveShare(DocumentShare share);

    /// <summary>Removes the shares the link made. Takes effect on <see cref="SaveChangesAsync"/>.</summary>
    Task RemoveSharesByLinkAsync(Guid linkId, CancellationToken cancellationToken = default);

    /// <summary>The document's live (unrevoked) link of this kind, expired or not, or null.</summary>
    Task<DocumentLink?> GetLiveLinkAsync(Guid documentId, LinkKind kind, CancellationToken cancellationToken = default);

    /// <summary>The link with this token, revoked or expired ones included, or null.</summary>
    Task<DocumentLink?> GetLinkByTokenAsync(string token, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentLink>> ListLinksAsync(IReadOnlyCollection<Guid> linkIds, CancellationToken cancellationToken = default);

    /// <summary>Unrevoked links that expired at or before <paramref name="now"/> and haven't been swept, oldest expiry first.</summary>
    Task<IReadOnlyList<DocumentLink>> ListExpiredUnsweptLinksAsync(DateTime now, int limit, CancellationToken cancellationToken = default);

    Task AddLinkAsync(DocumentLink link, CancellationToken cancellationToken = default);

    Task<DocumentInvitation?> GetInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default);

    /// <summary>The address's invitation to the document, expired or not, or null.</summary>
    Task<DocumentInvitation?> GetInvitationAsync(Guid documentId, string address, CancellationToken cancellationToken = default);

    /// <summary>The document's invitations that haven't expired at <paramref name="now"/>, oldest first.</summary>
    Task<IReadOnlyList<DocumentInvitation>> ListInvitationsAsync(Guid documentId, DateTime now, CancellationToken cancellationToken = default);

    Task AddInvitationAsync(DocumentInvitation invitation, CancellationToken cancellationToken = default);

    void RemoveInvitation(DocumentInvitation invitation);

    /// <summary>Deletes, at once, the invitations of every document that expired at or before <paramref name="now"/>.</summary>
    Task DeleteExpiredInvitationsAsync(DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="action"/> in a transaction holding the workspace's sharing lock.</summary>
    Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
