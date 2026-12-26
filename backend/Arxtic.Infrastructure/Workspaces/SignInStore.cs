using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Runtime.Workspaces;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Arxtic.Infrastructure.Workspaces;

/// <summary>
/// The app's copy of people, their workspaces and their roles. Accounts decides all of it, so the list of someone's
/// workspaces is the whole truth about them: what it doesn't have, they are no longer a member of.
/// </summary>
public sealed class SignInStore(UsersDbContext users, WorkspacesDbContext db, CollabRevocations collab) : ISignInStore
{
    public async Task SaveAsync(SignedInPerson person, SignedInWorkspaces? workspaces, CancellationToken ct)
    {
        var user = await FindAsync(person.Sub, ct);
        if (user is null)
        {
            user = new User(person.Sub, person.Name, person.Email, person.Picture, person.EmailVerified);
            users.Users.Add(user);
            try
            {
                await users.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // A page's first requests arrive together. Another one was faster.
                users.ChangeTracker.Clear();
                user = await FindAsync(person.Sub, ct);
                if (user is null)
                    throw;
            }
        }
        else
        {
            user.Update(person.Name, person.Email, person.EmailVerified, person.Picture);
            await users.SaveChangesAsync(ct);
        }
        if (workspaces is not null)
            await SaveWorkspacesAsync(user.Id, workspaces, ct);
    }

    public async Task SaveWorkspacesAsync(string sub, SignedInWorkspaces workspaces, CancellationToken ct)
    {
        if (await FindAsync(sub, ct) is { } user)
            await SaveWorkspacesAsync(user.Id, workspaces, ct);
    }

    private Task<User?> FindAsync(string sub, CancellationToken ct) => users.Users.FirstOrDefaultAsync(u => u.Sub == sub, ct);

    private async Task SaveWorkspacesAsync(Guid userId, SignedInWorkspaces workspaces, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            try
            {
                var lost = await db.Database.CreateExecutionStrategy().ExecuteAsync(() => ApplyAsync(userId, workspaces, ct));
                // Only now that it is saved: they may be editing where they no longer may.
                await collab.RevokeAsync(lost.Select(workspaceId => (workspaceId, userId)));
                return;
            }
            // Another member of one of these workspaces signed in at the same time.
            catch (DbUpdateException ex) when (!again && ex is DbUpdateConcurrencyException
                or { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } })
            {
            }
        }
    }

    /// <summary>Returns the workspaces where the person can't edit any more.</summary>
    private async Task<IReadOnlyList<Guid>> ApplyAsync(Guid userId, SignedInWorkspaces news, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // One list at a time for each person, and never an older one after a newer one.
        var stored = await db.Database
            .SqlQuery<DateTimeOffset?>($"SELECT \"WorkspacesAt\" AS \"Value\" FROM \"Users\" WHERE \"Id\" = {userId} FOR UPDATE")
            .ToListAsync(ct);
        if (stored is not [var at] || at > news.IssuedAt)
            return [];

        var roles = await SaveWorkspacesAsync(news.Entries, ct);
        var lost = new List<Guid>();
        var left = new List<Guid>();
        foreach (var member in await db.WorkspaceMembers.Where(m => m.UserId == userId).ToListAsync(ct))
        {
            var known = roles.Remove(member.WorkspaceId, out var role);
            if (CollabRevocations.LosesCollabAccess(member.Role, known ? role : (WorkspaceRole?)null))
                lost.Add(member.WorkspaceId);
            if (known)
            {
                member.SetRole(role);
                continue;
            }
            db.WorkspaceMembers.Remove(member);
            left.Add(member.WorkspaceId);
        }
        db.WorkspaceMembers.AddRange(roles.Select(entry => new WorkspaceMember(entry.Key, userId, entry.Value)));
        await db.SaveChangesAsync(ct);
        if (left.Count > 0)
        {
            // Whoever leaves a workspace leaves its documents and groups too, and isn't its guest from then on (CONTRACTS C16.6).
            await db.Database.ExecuteSqlAsync($"DELETE FROM document_shares WHERE user_id = {userId} AND workspace_id = ANY ({left})", ct);
            await db.Database.ExecuteSqlAsync($"DELETE FROM share_group_members WHERE user_id = {userId} AND workspace_id = ANY ({left})", ct);
        }
        await db.Database.ExecuteSqlAsync($"UPDATE \"Users\" SET \"WorkspacesAt\" = {news.IssuedAt} WHERE \"Id\" = {userId}", ct);
        await transaction.CommitAsync(ct);
        return lost;
    }

    /// <summary>Creates and updates the workspaces. Returns the person's role in each, without the deleted ones.</summary>
    private async Task<Dictionary<Guid, WorkspaceRole>> SaveWorkspacesAsync(IReadOnlyList<ClaimedWorkspace> entries, CancellationToken ct)
    {
        var ids = entries.Select(entry => entry.Id).ToList();
        var slugs = entries.Select(entry => entry.Slug).ToList();
        var rows = await db.Workspaces.Where(w => ids.Contains(w.ExternalId) || slugs.Contains(w.Slug)).ToDictionaryAsync(w => w.ExternalId, ct);

        // Slugs move between workspaces when people rename them. Whoever Accounts names now gets the slug.
        foreach (var entry in entries)
            if (rows.Values.FirstOrDefault(w => w.Slug == entry.Slug) is { } holder && holder.ExternalId != entry.Id &&
                (!rows.TryGetValue(entry.Id, out var row) || row.Takes(entry.Revision)))
                holder.GiveSlugAway();
        await db.SaveChangesAsync(ct);

        var roles = new Dictionary<Guid, WorkspaceRole>();
        foreach (var entry in entries)
        {
            var plan = entry.Entitlements.Serialize();
            if (!rows.TryGetValue(entry.Id, out var row))
                row = db.Workspaces.Add(new Workspace(
                    entry.Id, Enum.Parse<WorkspaceKind>(entry.Kind, ignoreCase: true), entry.Name, entry.Slug, plan, entry.Revision)).Entity;
            else
                row.Update(entry.Name, entry.Slug, plan, entry.Revision);
            if (!row.IsDeleted)
                roles[row.Id] = Enum.Parse<WorkspaceRole>(entry.Role);
        }
        return roles;
    }
}
