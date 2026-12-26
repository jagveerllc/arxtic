using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Workspaces;

/// <summary>
/// Erases a deleted Team: it is hidden and nobody keeps editing in it, then its content goes, then its members. The row
/// stays, so that an older sign-in can't bring it back.
/// </summary>
public sealed class TeamEraser(
    WorkspacesDbContext db, WorkspaceContentEraser content, CollabRevocations collab, TimeProvider clock, ILogger<TeamEraser> logger)
    : ITeamEraser
{
    public async Task<IReadOnlyList<string>> ListAsync(string? after, int limit, CancellationToken ct)
    {
        var teams = db.Workspaces.Where(w => w.Kind == WorkspaceKind.Team && w.ErasedAtUtc == null);
        if (after is not null)
            teams = teams.Where(w => string.Compare(w.ExternalId, after) > 0);
        return await teams.OrderBy(w => w.ExternalId).Take(limit).Select(w => w.ExternalId).ToListAsync(ct);
    }

    public async Task EraseAsync(string workspaceId, long? revision, CancellationToken ct)
    {
        if (await db.Workspaces.FirstOrDefaultAsync(w => w.ExternalId == workspaceId && w.ErasedAtUtc == null, ct) is not { } team)
            return;

        if (!team.IsDeleted)
        {
            team.MarkDeleted(clock.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
            var people = await db.WorkspaceMembers.Where(m => m.WorkspaceId == team.Id).Select(m => m.UserId).ToListAsync(ct);
            var guests = await db.Database
                .SqlQuery<Guid>($"SELECT DISTINCT user_id AS \"Value\" FROM document_shares WHERE workspace_id = {team.Id}")
                .ToListAsync(ct);
            await collab.RevokeAsync(team.Id, people.Union(guests));
        }

        var erased = await content.EraseAsync([team.Id], ct);
        await db.WorkspaceMembers.Where(m => m.WorkspaceId == team.Id).ExecuteDeleteAsync(ct);
        team.MarkErased(clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Team {WorkspaceId} had {Documents} documents and {Projects} projects", team.Id, erased.Documents, erased.Projects);
    }
}
