using Arxtic.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Workspaces;

public class WorkspaceRepository : IWorkspaceRepository
{
    private readonly WorkspacesDbContext _db;

    public WorkspaceRepository(WorkspacesDbContext db)
    {
        _db = db;
    }

    public async Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        await _db.Workspaces.FindAsync([id], cancellationToken);

    public Task<Workspace?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return _db.Workspaces.FirstOrDefaultAsync(w => w.Slug == normalized && w.DeletedAtUtc == null, cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceMembership>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var rows = await (
                from member in _db.WorkspaceMembers.AsNoTracking()
                join workspace in _db.Workspaces.AsNoTracking() on member.WorkspaceId equals workspace.Id
                where member.UserId == userId && workspace.DeletedAtUtc == null
                select new { workspace, member.Role })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new WorkspaceMembership(r.workspace, r.Role)).ToList();
    }

    public async Task<WorkspaceMember?> GetMemberAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken = default) =>
        await _db.WorkspaceMembers.FindAsync([workspaceId, userId], cancellationToken);

    public async Task<IReadOnlyList<Guid>> ListDocumentGuestsAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await _db.Database.SqlQuery<Guid>($"SELECT DISTINCT user_id AS \"Value\" FROM document_shares WHERE workspace_id = {workspaceId}")
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<WorkspaceMember>> ListMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await _db.WorkspaceMembers
            .AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId)
            .OrderBy(m => m.JoinedAtUtc)
            .ToListAsync(cancellationToken);
}
