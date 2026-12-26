using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Runtime.SignIn;
using Jagveer.Platform.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// <see cref="IDocumentSharingRepository"/>. A link is found by its token's hash, and a new one is stored with its
/// token sealed.
/// </summary>
public sealed class DocumentSharingRepository(DocumentsDbContext db, AppSecret app) : IDocumentSharingRepository
{
    // pg_advisory_xact_lock(int, int): this class id plus a hash of the workspace id.
    private const int WorkspaceSharingLockClass = 0x5348_0001;

    public Task<DocumentShare?> GetShareAsync(Guid shareId, CancellationToken cancellationToken = default) =>
        db.Shares.FirstOrDefaultAsync(s => s.Id == shareId, cancellationToken);

    public Task<DocumentShare?> GetShareAsync(Guid documentId, Guid userId, ShareSource source, CancellationToken cancellationToken = default) =>
        db.Shares.FirstOrDefaultAsync(s => s.DocumentId == documentId && s.UserId == userId && s.Source == source, cancellationToken);

    public async Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.Shares.Where(s => s.DocumentId == documentId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentShare>> ListSharesAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        await db.Shares.Where(s => s.DocumentId == documentId && s.UserId == userId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentShare>> ListSharesForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await db.Shares.AsNoTracking().Where(s => s.UserId == userId)
            .OrderByDescending(s => s.UpdatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentShare>> ListSharesByGroupShareAsync(Guid groupShareId, CancellationToken cancellationToken = default) =>
        await db.Shares.Where(s => s.GroupShareId == groupShareId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentShare>> ListSharesByGroupSharesAsync(
        IReadOnlyCollection<Guid> groupShareIds, CancellationToken cancellationToken = default)
    {
        if (groupShareIds.Count == 0)
            return [];
        var ids = groupShareIds.Distinct().ToList();
        return await db.Shares.Where(s => s.GroupShareId != null && ids.Contains(s.GroupShareId.Value)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> ListUserIdsByLinkAsync(Guid linkId, CancellationToken cancellationToken = default) =>
        await db.Shares.Where(s => s.LinkId == linkId).Select(s => s.UserId).Distinct().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> ListActiveShareUserIdsAsync(Guid workspaceId, DateTime now, CancellationToken cancellationToken = default) =>
        await (from share in db.Shares
               where share.WorkspaceId == workspaceId
               join link in db.Links on share.LinkId equals link.Id into links
               from link in links.DefaultIfEmpty()
               where share.Source == ShareSource.Direct || share.Source == ShareSource.Group
                     || (link != null && link.Kind == LinkKind.Signed && link.RevokedAt == null
                         && (link.ExpiresAt == null || link.ExpiresAt > now))
               select share.UserId).Distinct().ToListAsync(cancellationToken);

    public async Task<IReadOnlyCollection<Guid>> ListRestrictedWithoutShareAsync(
        Guid workspaceId, Guid userId, bool toEdit, bool canEdit, DateTime now, CancellationToken cancellationToken = default)
    {
        var shares = db.Shares.Where(s => s.WorkspaceId == workspaceId && s.UserId == userId);
        shares = toEdit
            ? shares.Where(s => canEdit && s.Source != ShareSource.Link && s.Access == ShareAccess.Edit)
            : shares.Where(s => s.Source != ShareSource.Link || db.Links.Any(l =>
                l.Id == s.LinkId && l.Kind == LinkKind.Signed && l.RevokedAt == null && (l.ExpiresAt == null || l.ExpiresAt > now)));
        return await db.Documents
            .Where(d => d.WorkspaceId == workspaceId && d.Restricted && !shares.Any(s => s.DocumentId == d.Id))
            .Select(d => d.Id).ToListAsync(cancellationToken);
    }

    public async Task AddShareAsync(DocumentShare share, CancellationToken cancellationToken = default) =>
        await db.Shares.AddAsync(share, cancellationToken);

    public void RemoveShare(DocumentShare share) => db.Shares.Remove(share);

    public async Task RemoveSharesByLinkAsync(Guid linkId, CancellationToken cancellationToken = default) =>
        db.Shares.RemoveRange(await db.Shares.Where(s => s.LinkId == linkId).ToListAsync(cancellationToken));

    public Task<DocumentLink?> GetLiveLinkAsync(Guid documentId, LinkKind kind, CancellationToken cancellationToken = default) =>
        db.Links.FirstOrDefaultAsync(l => l.DocumentId == documentId && l.Kind == kind && l.RevokedAt == null, cancellationToken);

    public Task<DocumentLink?> GetLinkByTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        var hash = SecretTokens.Hash(token);
        return db.Links.FirstOrDefaultAsync(l => l.TokenHash == hash, cancellationToken);
    }

    public async Task<IReadOnlyList<DocumentLink>> ListLinksAsync(IReadOnlyCollection<Guid> linkIds, CancellationToken cancellationToken = default)
    {
        if (linkIds.Count == 0)
            return [];
        var ids = linkIds.Distinct().ToList();
        return await db.Links.Where(l => ids.Contains(l.Id)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DocumentLink>> ListExpiredUnsweptLinksAsync(DateTime now, int limit, CancellationToken cancellationToken = default) =>
        await db.Links
            .Where(l => l.RevokedAt == null && l.ExpiryProcessedAt == null && l.ExpiresAt != null && l.ExpiresAt <= now)
            .OrderBy(l => l.ExpiresAt).ThenBy(l => l.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task AddLinkAsync(DocumentLink link, CancellationToken cancellationToken = default)
    {
        link.SealToken(app.Seal(StoredSecrets.DocumentLink, link.Id, link.StoredToken));
        await db.Links.AddAsync(link, cancellationToken);
    }

    public Task<DocumentInvitation?> GetInvitationAsync(Guid invitationId, CancellationToken cancellationToken = default) =>
        db.Invitations.FirstOrDefaultAsync(i => i.Id == invitationId, cancellationToken);

    public Task<DocumentInvitation?> GetInvitationAsync(Guid documentId, string address, CancellationToken cancellationToken = default) =>
        db.Invitations.FirstOrDefaultAsync(i => i.DocumentId == documentId && i.Address == address, cancellationToken);

    public async Task<IReadOnlyList<DocumentInvitation>> ListInvitationsAsync(Guid documentId, DateTime now, CancellationToken cancellationToken = default) =>
        await db.Invitations.Where(i => i.DocumentId == documentId && i.ExpiresAt > now)
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).ToListAsync(cancellationToken);

    public async Task AddInvitationAsync(DocumentInvitation invitation, CancellationToken cancellationToken = default) =>
        await db.Invitations.AddAsync(invitation, cancellationToken);

    public void RemoveInvitation(DocumentInvitation invitation) => db.Invitations.Remove(invitation);

    public Task DeleteExpiredInvitationsAsync(DateTime now, CancellationToken cancellationToken = default) =>
        db.Invitations.Where(i => i.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);

    public Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({WorkspaceSharingLockClass}, {workspaceId.GetHashCode()})", cancellationToken);
            await action(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
