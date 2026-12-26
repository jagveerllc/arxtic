using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Workspaces;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Users;

/// <summary>
/// Erases someone who deleted their account. Their Personal workspace goes with everything in it, and so does what belonged
/// to them anywhere else: archives, API keys, conversations, notifications, shares and connected accounts. Teams keep their
/// content, shown as by a former member. While an export, an import or a source check still runs for something that goes,
/// it stops (<see cref="ErasureWaitingException"/>) and is repeated. Every step may happen twice, and the person's own row
/// goes last, because it is what finds the rest.
/// </summary>
public sealed class AccountEraser(
    UsersDbContext users,
    WorkspacesDbContext workspaces,
    WorkspaceContentEraser content,
    IPersonalDocumentRepository personalDocuments,
    CollabRevocations collab,
    TimeProvider clock,
    ILogger<AccountEraser> logger) : IAccountEraser
{
    /// <summary>What a suggestion by an erased person, their agent or the assistant for them is attributed to.</summary>
    public const string FormerMember = "A former member";
    public const string FormerMembersAgent = "A former member's agent";
    public const string AssistantForFormerMember = "Arxtic for a former member";

    public async Task EraseAsync(string sub, CancellationToken cancellationToken)
    {
        if (await users.Users.Where(u => u.Sub == sub).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken) is not { } userId)
            return;

        var memberOf = await workspaces.WorkspaceMembers.Where(m => m.UserId == userId)
            .Select(m => m.WorkspaceId).ToListAsync(cancellationToken);
        var personal = await workspaces.Workspaces
            .Where(w => w.Kind == WorkspaceKind.Personal && memberOf.Contains(w.Id))
            .ToListAsync(cancellationToken);
        var personalIds = personal.Select(w => w.Id).ToArray();
        var sharedWith = await Ids($"SELECT DISTINCT workspace_id AS \"Value\" FROM document_shares WHERE user_id = {userId}", cancellationToken);

        // First nobody keeps editing as them, and their Personal workspace is hidden. Its membership stays until its content
        // is gone, to find it again.
        await workspaces.WorkspaceMembers.Where(m => m.UserId == userId && !personalIds.Contains(m.WorkspaceId))
            .ExecuteDeleteAsync(cancellationToken);
        foreach (var workspace in personal)
            workspace.MarkDeleted(clock.GetUtcNow().UtcDateTime);
        await workspaces.SaveChangesAsync(cancellationToken);
        foreach (var workspaceId in memberOf.Concat(sharedWith).Distinct())
            await collab.RevokeAsync(workspaceId, [userId]);

        var erased = await content.EraseAsync(personalIds, cancellationToken);
        await content.EraseArchivesAsync(userId, [], cancellationToken);

        await Sql($"DELETE FROM assistant_runs WHERE user_id = {userId}", cancellationToken);
        // Their notifications, and those they caused in others' inboxes, whose titles name them ("Ada mentioned you") or
        // their agent (a live section's "changes waiting" for its suggestion records them as actor too).
        await Sql($"DELETE FROM notifications WHERE user_id = {userId} OR actor_user_id = {userId}", cancellationToken);
        await Sql($"UPDATE comments SET via_agent = NULL WHERE author_user_id = {userId} AND via_agent IS NOT NULL", cancellationToken);
        await Sql($"DELETE FROM comment_mentions WHERE user_id = {userId}", cancellationToken);
        await Sql($"DELETE FROM comment_reactions WHERE user_id = {userId}", cancellationToken);
        // Nobody is left to do what was assigned to them; the threads stay, unassigned.
        await Sql($"""
            UPDATE comment_threads SET assigned_to_user_id = NULL, assigned_by_user_id = NULL, assigned_at = NULL
            WHERE assigned_to_user_id = {userId}
            """, cancellationToken);
        await Sql($"DELETE FROM document_mentions WHERE user_id = {userId}", cancellationToken);
        await Sql($"DELETE FROM share_group_members WHERE user_id = {userId}", cancellationToken);
        await Sql($"DELETE FROM document_shares WHERE user_id = {userId}", cancellationToken);
        await Sql($"DELETE FROM document_invitations WHERE created_by_user_id = {userId}", cancellationToken);
        await personalDocuments.DeleteForUserAsync(userId, cancellationToken);
        // The documents they owned in teams keep their reviews, with nobody to remind until someone else is set.
        await Sql($"UPDATE document_reviews SET owner_user_id = NULL, owner_since = NULL, reminded_due_at = NULL, reminded_stage = NULL WHERE owner_user_id = {userId}", cancellationToken);
        await Sql($"UPDATE weekly_reports SET reader_user_ids = array_remove(reader_user_ids, {userId}) WHERE {userId} = ANY(reader_user_ids)", cancellationToken);
        // Their suggestions in teams stay, by a former member: the name each row keeps (and a summary that starts with
        // it, "Ada suggested changes to 2 blocks") no longer names them.
        await Sql($"""
            UPDATE suggestions AS s
            SET author_name = n.name,
                summary = CASE WHEN s.author_name <> '' AND starts_with(s.summary, s.author_name)
                               THEN left(n.name || substr(s.summary, length(s.author_name) + 1), {Suggestion.MaxSummaryLength})
                               ELSE s.summary END
            FROM (VALUES ('Person', {FormerMember}), ('Agent', {FormerMembersAgent}), ('Assistant', {AssistantForFormerMember})) AS n (kind, name)
            WHERE s.author_user_id = {userId} AND s.author_kind = n.kind AND s.author_name <> n.name
            """, cancellationToken);
        // Jobs they asked for (a section run's usage goes to an Owner then, as for a member who left).
        await Sql($"UPDATE \"UpdateJobs\" SET \"RequestedByUserId\" = NULL WHERE \"RequestedByUserId\" = {userId}", cancellationToken);
        // The accounts they connected, in teams too: those are theirs.
        await content.EraseAccountsAsync(
            await Ids($"SELECT \"Id\" AS \"Value\" FROM \"OutsideAccounts\" WHERE \"ConnectedBy\" = {userId}", cancellationToken),
            cancellationToken);
        // The activity log (C50.5): entries about their agent tokens and connected accounts go with them; the rest stay,
        // by and about a former member.
        await Sql($"""
            DELETE FROM workspace_activity
            WHERE (actor_user_id = {userId} OR person_user_id = {userId})
              AND (action LIKE 'agent\_token.%' OR action LIKE 'account.%')
            """, cancellationToken);
        await Sql($"UPDATE workspace_activity SET actor_user_id = NULL WHERE actor_user_id = {userId}", cancellationToken);
        await Sql($"UPDATE workspace_activity SET person_user_id = NULL WHERE person_user_id = {userId}", cancellationToken);
        await workspaces.WorkspaceMembers.Where(m => m.UserId == userId || personalIds.Contains(m.WorkspaceId))
            .ExecuteDeleteAsync(cancellationToken);
        // Its content gone, the Personal workspace's row goes too: nothing keeps their name or slug.
        await workspaces.Workspaces.Where(w => personalIds.Contains(w.Id)).ExecuteDeleteAsync(cancellationToken);
        await users.Users.Where(u => u.Id == userId).ExecuteDeleteAsync(cancellationToken);

        logger.LogInformation("User {UserId} had {Documents} documents and {Projects} projects of their own",
            userId, erased.Documents, erased.Projects);
    }

    private async Task<Guid[]> Ids(FormattableString sql, CancellationToken cancellationToken) =>
        (await users.Database.SqlQuery<Guid>(sql).ToListAsync(cancellationToken)).ToArray();

    private Task<int> Sql(FormattableString sql, CancellationToken cancellationToken) =>
        users.Database.ExecuteSqlInterpolatedAsync(sql, cancellationToken);
}
