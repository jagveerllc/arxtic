using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>Groups over the Documents context, the same unit of work as <see cref="DocumentSharingRepository"/>.</summary>
public sealed class ShareGroupRepository(DocumentsDbContext db) : IShareGroupRepository
{
    public Task<ShareGroup?> GetAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        db.ShareGroups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);

    public async Task<IReadOnlyList<ShareGroup>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.ShareGroups.Where(g => g.WorkspaceId == workspaceId).OrderBy(g => g.NameKey).ThenBy(g => g.Id).ToListAsync(cancellationToken);

    public Task<ShareGroup?> GetByNameKeyAsync(Guid workspaceId, string nameKey, CancellationToken cancellationToken = default) =>
        db.ShareGroups.FirstOrDefaultAsync(g => g.WorkspaceId == workspaceId && g.NameKey == nameKey, cancellationToken);

    public async Task AddAsync(ShareGroup group, CancellationToken cancellationToken = default) =>
        await db.ShareGroups.AddAsync(group, cancellationToken);

    public void Remove(ShareGroup group) => db.ShareGroups.Remove(group);

    public async Task<IReadOnlyList<ShareGroupMember>> ListMembersAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        await db.ShareGroupMembers.Where(m => m.GroupId == groupId).OrderBy(m => m.AddedAt).ThenBy(m => m.UserId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> CountMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.ShareGroupMembers.Where(m => m.WorkspaceId == workspaceId)
            .GroupBy(m => m.GroupId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> CountSharesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.GroupShares.Where(s => s.WorkspaceId == workspaceId)
            .GroupBy(s => s.GroupId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

    public Task<ShareGroupMember?> GetMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken = default) =>
        db.ShareGroupMembers.FirstOrDefaultAsync(m => m.GroupId == groupId && m.UserId == userId, cancellationToken);

    public async Task AddMemberAsync(ShareGroupMember member, CancellationToken cancellationToken = default) =>
        await db.ShareGroupMembers.AddAsync(member, cancellationToken);

    public void RemoveMember(ShareGroupMember member) => db.ShareGroupMembers.Remove(member);

    public Task<DocumentGroupShare?> GetShareAsync(Guid groupShareId, CancellationToken cancellationToken = default) =>
        db.GroupShares.FirstOrDefaultAsync(s => s.Id == groupShareId, cancellationToken);

    public Task<DocumentGroupShare?> GetShareAsync(Guid documentId, Guid groupId, CancellationToken cancellationToken = default) =>
        db.GroupShares.FirstOrDefaultAsync(s => s.DocumentId == documentId && s.GroupId == groupId, cancellationToken);

    public async Task<IReadOnlyList<DocumentGroupShare>> ListSharesForDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.GroupShares.Where(s => s.DocumentId == documentId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentGroupShare>> ListSharesForGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        await db.GroupShares.Where(s => s.GroupId == groupId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);

    public async Task AddShareAsync(DocumentGroupShare share, CancellationToken cancellationToken = default) =>
        await db.GroupShares.AddAsync(share, cancellationToken);

    public void RemoveShare(DocumentGroupShare share) => db.GroupShares.Remove(share);
}
