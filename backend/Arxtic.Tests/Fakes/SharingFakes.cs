using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Runtime.SignIn;

namespace Arxtic.Tests.Fakes;

/// <summary>Shares and links in memory (CONTRACTS C16.2), with the same "live" and "active" rules as the SQL.</summary>
public sealed class InMemoryDocumentSharingRepository : IDocumentSharingRepository
{
    public List<DocumentShare> Shares { get; } = [];
    public List<DocumentLink> Links { get; } = [];
    public List<DocumentInvitation> Invitations { get; } = [];
    public int SaveCount { get; private set; }

    /// <summary>The documents, for a test with restricted ones.</summary>
    public InMemoryDocumentRepository? Documents { get; init; }

    /// <summary>How many times the workspace lock was taken.</summary>
    public int Locks { get; private set; }

    public Task<DocumentShare?> GetShareAsync(Guid shareId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Shares.FirstOrDefault(s => s.Id == shareId));

    public Task<DocumentShare?> GetShareAsync(Guid documentId, Guid userId, ShareSource source, CancellationToken cancellationToken = default) =>
        Task.FromResult(Shares.FirstOrDefault(s => s.DocumentId == documentId && s.UserId == userId && s.Source == source));

    public Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentShare>>(Shares.Where(s => s.DocumentId == documentId).OrderBy(s => s.CreatedAt).ToList());

    public Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentShare>>(Shares.Where(s => s.DocumentId == documentId && s.UserId == userId).ToList());

    public Task<IReadOnlyList<DocumentShare>> ListSharesForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentShare>>(Shares.Where(s => s.UserId == userId).OrderByDescending(s => s.UpdatedAt).ToList());

    public Task<IReadOnlyList<DocumentShare>> ListSharesByGroupShareAsync(Guid groupShareId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentShare>>(Shares.Where(s => s.GroupShareId == groupShareId).ToList());

    public Task<IReadOnlyList<DocumentShare>> ListSharesByGroupSharesAsync(IReadOnlyCollection<Guid> groupShareIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentShare>>(Shares.Where(s => s.GroupShareId is { } id && groupShareIds.Contains(id)).ToList());

    public Task<IReadOnlyList<Guid>> ListUserIdsByLinkAsync(Guid linkId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Shares.Where(s => s.LinkId == linkId).Select(s => s.UserId).Distinct().ToList());

    public Task<IReadOnlyList<Guid>> ListActiveShareUserIdsAsync(Guid workspaceId, DateTime now, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Shares
            .Where(s => s.WorkspaceId == workspaceId)
            .Where(s => s.Source is ShareSource.Direct or ShareSource.Group
                        || Links.Any(l => l.Id == s.LinkId && l.Kind == LinkKind.Signed && l.IsActiveAt(now)))
            .Select(s => s.UserId).Distinct().ToList());

    public Task<IReadOnlyCollection<Guid>> ListRestrictedWithoutShareAsync(
        Guid workspaceId, Guid userId, bool toEdit, bool canEdit, DateTime now, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<Guid>>((Documents?.Documents ?? [])
            .Where(d => d.WorkspaceId == workspaceId && d.Restricted)
            .Where(d => DocumentAccess.Highest(Shares.Where(s => s.DocumentId == d.Id && s.UserId == userId), Links, now) is not { } grant
                        || (toEdit && (!canEdit || grant < ShareAccess.Edit)))
            .Select(d => d.Id).ToList());

    public Task AddShareAsync(DocumentShare share, CancellationToken cancellationToken = default)
    {
        if (share.GroupShareId is null
            && Shares.Any(s => s.GroupShareId is null && s.DocumentId == share.DocumentId && s.UserId == share.UserId && s.Source == share.Source))
            throw new InvalidOperationException("unique (document_id, user_id, source) where group_share_id is null");
        if (share.GroupShareId is { } groupShareId && Shares.Any(s => s.GroupShareId == groupShareId && s.UserId == share.UserId))
            throw new InvalidOperationException("unique (group_share_id, user_id)");
        Shares.Add(share);
        return Task.CompletedTask;
    }

    public void RemoveShare(DocumentShare share) => Shares.Remove(share);

    public Task RemoveSharesByLinkAsync(Guid linkId, CancellationToken cancellationToken = default)
    {
        Shares.RemoveAll(s => s.LinkId == linkId);
        return Task.CompletedTask;
    }

    public Task<DocumentLink?> GetLiveLinkAsync(Guid documentId, LinkKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(Links.FirstOrDefault(l => l.DocumentId == documentId && l.Kind == kind && !l.IsRevoked));

    public Task<DocumentLink?> GetLinkByTokenAsync(string token, CancellationToken cancellationToken = default) =>
        Task.FromResult(Links.FirstOrDefault(l => l.TokenHash == SecretTokens.Hash(token)));

    public Task<IReadOnlyList<DocumentLink>> ListLinksAsync(IReadOnlyCollection<Guid> linkIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentLink>>(Links.Where(l => linkIds.Contains(l.Id)).ToList());

    public Task<IReadOnlyList<DocumentLink>> ListExpiredUnsweptLinksAsync(DateTime now, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentLink>>(Links
            .Where(l => !l.IsRevoked && l.ExpiryProcessedAt is null && l.ExpiresAt is { } expires && expires <= now)
            .OrderBy(l => l.ExpiresAt).Take(limit).ToList());

    public Task AddLinkAsync(DocumentLink link, CancellationToken cancellationToken = default)
    {
        if (Links.Any(l => l.DocumentId == link.DocumentId && l.Kind == link.Kind && !l.IsRevoked))
            throw new InvalidOperationException("unique (document_id, kind) where revoked_at is null");
        link.SealToken(TestCredentials.App().Seal(StoredSecrets.DocumentLink, link.Id, link.StoredToken));
        Links.Add(link);
        return Task.CompletedTask;
    }

    /// <summary>The token in the link's URL.</summary>
    public static string Token(DocumentLink link) =>
        TestCredentials.App().Open(StoredSecrets.DocumentLink, link.Id, link.StoredToken)!;

    public Task<DocumentInvitation?> GetInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Invitations.FirstOrDefault(i => i.Id == invitationId));

    public Task<DocumentInvitation?> GetInvitationAsync(Guid documentId, string address, CancellationToken cancellationToken = default) =>
        Task.FromResult(Invitations.FirstOrDefault(i => i.DocumentId == documentId && i.Address == address));

    public Task<IReadOnlyList<DocumentInvitation>> ListInvitationsAsync(Guid documentId, DateTime now, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentInvitation>>(Invitations
            .Where(i => i.DocumentId == documentId && i.ExpiresAt > now).OrderBy(i => i.CreatedAt).ToList());

    public Task AddInvitationAsync(DocumentInvitation invitation, CancellationToken cancellationToken = default)
    {
        Invitations.Add(invitation);
        return Task.CompletedTask;
    }

    public void RemoveInvitation(DocumentInvitation invitation) => Invitations.Remove(invitation);

    public Task DeleteExpiredInvitationsAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        Invitations.RemoveAll(i => i.ExpiresAt <= now);
        return Task.CompletedTask;
    }

    public async Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        Locks++;
        await action(cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        SaveCount++;
        return Task.CompletedTask;
    }
}

/// <summary>Groups in memory (CONTRACTS C16.8), with the same unique keys as the SQL.</summary>
public sealed class InMemoryShareGroupRepository : IShareGroupRepository
{
    public List<ShareGroup> Groups { get; } = [];
    public List<ShareGroupMember> Members { get; } = [];
    public List<DocumentGroupShare> Shares { get; } = [];

    public Task<ShareGroup?> GetAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Groups.FirstOrDefault(g => g.Id == groupId));

    public Task<IReadOnlyList<ShareGroup>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ShareGroup>>(Groups.Where(g => g.WorkspaceId == workspaceId)
            .OrderBy(g => g.NameKey, StringComparer.Ordinal).ThenBy(g => g.Id).ToList());

    public Task<ShareGroup?> GetByNameKeyAsync(Guid workspaceId, string nameKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(Groups.FirstOrDefault(g => g.WorkspaceId == workspaceId && g.NameKey == nameKey));

    public Task AddAsync(ShareGroup group, CancellationToken cancellationToken = default)
    {
        if (Groups.Any(g => g.WorkspaceId == group.WorkspaceId && g.NameKey == group.NameKey))
            throw new InvalidOperationException("unique (workspace_id, name_key)");
        Groups.Add(group);
        return Task.CompletedTask;
    }

    /// <summary>Like the foreign keys' cascade: its members and group shares go too.</summary>
    public void Remove(ShareGroup group)
    {
        Groups.Remove(group);
        Members.RemoveAll(m => m.GroupId == group.Id);
        Shares.RemoveAll(s => s.GroupId == group.Id);
    }

    public Task<IReadOnlyList<ShareGroupMember>> ListMembersAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ShareGroupMember>>(Members.Where(m => m.GroupId == groupId).OrderBy(m => m.AddedAt).ThenBy(m => m.UserId).ToList());

    public Task<IReadOnlyDictionary<Guid, int>> CountMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(Members.Where(m => m.WorkspaceId == workspaceId)
            .GroupBy(m => m.GroupId).ToDictionary(g => g.Key, g => g.Count()));

    public Task<IReadOnlyDictionary<Guid, int>> CountSharesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(Shares.Where(s => s.WorkspaceId == workspaceId)
            .GroupBy(s => s.GroupId).ToDictionary(g => g.Key, g => g.Count()));

    public Task<ShareGroupMember?> GetMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Members.FirstOrDefault(m => m.GroupId == groupId && m.UserId == userId));

    public Task AddMemberAsync(ShareGroupMember member, CancellationToken cancellationToken = default)
    {
        if (Members.Any(m => m.GroupId == member.GroupId && m.UserId == member.UserId))
            throw new InvalidOperationException("primary key (group_id, user_id)");
        Members.Add(member);
        return Task.CompletedTask;
    }

    public void RemoveMember(ShareGroupMember member) => Members.Remove(member);

    public Task<DocumentGroupShare?> GetShareAsync(Guid groupShareId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Shares.FirstOrDefault(s => s.Id == groupShareId));

    public Task<DocumentGroupShare?> GetShareAsync(Guid documentId, Guid groupId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Shares.FirstOrDefault(s => s.DocumentId == documentId && s.GroupId == groupId));

    public Task<IReadOnlyList<DocumentGroupShare>> ListSharesForDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentGroupShare>>(Shares.Where(s => s.DocumentId == documentId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToList());

    public Task<IReadOnlyList<DocumentGroupShare>> ListSharesForGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentGroupShare>>(Shares.Where(s => s.GroupId == groupId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToList());

    public Task AddShareAsync(DocumentGroupShare share, CancellationToken cancellationToken = default)
    {
        if (Shares.Any(s => s.DocumentId == share.DocumentId && s.GroupId == share.GroupId))
            throw new InvalidOperationException("unique (document_id, group_id)");
        Shares.Add(share);
        return Task.CompletedTask;
    }

    public void RemoveShare(DocumentGroupShare share) => Shares.Remove(share);
}

/// <summary>A document's link with a token of its own, as the commands make one.</summary>
public static class NewLink
{
    public static DocumentLink Signed(Document document, ShareAccess access, DateTime? expiresAt, Guid by, DateTime now)
    {
        var token = SecretTokens.Create(string.Empty);
        return DocumentLink.Signed(document, token, SecretTokens.Hash(token), access, expiresAt, by, now);
    }

    public static DocumentLink PublicPage(Document document, bool showCitations, bool showWaiting, DateTime? expiresAt, Guid by, DateTime now)
    {
        var token = SecretTokens.Create(string.Empty);
        return DocumentLink.PublicPage(document, token, SecretTokens.Hash(token), showCitations, showWaiting, expiresAt, by, now);
    }
}
