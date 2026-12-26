namespace Arxtic.Domain.Documents;

/// <summary>
/// Groups, their members and the documents shared with them (CONTRACTS C16.8). The same unit of work as
/// <see cref="IDocumentSharingRepository"/>: its <c>SaveChangesAsync</c> and <c>ExecuteLockedAsync</c> cover these
/// too, and every change that adds or removes Group shares runs inside the workspace's sharing lock.
/// </summary>
public interface IShareGroupRepository
{
    Task<ShareGroup?> GetAsync(Guid groupId, CancellationToken cancellationToken = default);

    /// <summary>The workspace's groups by name.</summary>
    Task<IReadOnlyList<ShareGroup>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task<ShareGroup?> GetByNameKeyAsync(Guid workspaceId, string nameKey, CancellationToken cancellationToken = default);

    Task AddAsync(ShareGroup group, CancellationToken cancellationToken = default);

    void Remove(ShareGroup group);

    /// <summary>The group's members, oldest first.</summary>
    Task<IReadOnlyList<ShareGroupMember>> ListMembersAsync(Guid groupId, CancellationToken cancellationToken = default);

    /// <summary>How many members each of the workspace's groups has (groups without members are left out).</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>How many documents each of the workspace's groups is shared with (groups without any are left out).</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountSharesAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task<ShareGroupMember?> GetMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken = default);

    Task AddMemberAsync(ShareGroupMember member, CancellationToken cancellationToken = default);

    void RemoveMember(ShareGroupMember member);

    Task<DocumentGroupShare?> GetShareAsync(Guid groupShareId, CancellationToken cancellationToken = default);

    Task<DocumentGroupShare?> GetShareAsync(Guid documentId, Guid groupId, CancellationToken cancellationToken = default);

    /// <summary>The groups a document is shared with, oldest first.</summary>
    Task<IReadOnlyList<DocumentGroupShare>> ListSharesForDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The documents a group is shared with.</summary>
    Task<IReadOnlyList<DocumentGroupShare>> ListSharesForGroupAsync(Guid groupId, CancellationToken cancellationToken = default);

    Task AddShareAsync(DocumentGroupShare share, CancellationToken cancellationToken = default);

    void RemoveShare(DocumentGroupShare share);
}
