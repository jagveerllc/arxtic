using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Sharing.Groups;

/// <summary>
/// Keeps each group's <see cref="ShareSource.Group"/> shares in step with its members and the documents it is shared
/// with (CONTRACTS C16.8), and builds the group views. Every change runs inside the workspace's sharing lock
/// (<see cref="IDocumentSharingRepository.ExecuteLockedAsync"/>) and removes the Group shares it ends itself, so the
/// rows never outlive their group share or membership.
/// </summary>
public sealed class GroupSharing(
    IShareGroupRepository groups,
    IDocumentSharingRepository sharing,
    IDocumentRepository documents,
    IUserRepository users,
    IWorkspaceRepository workspaces,
    TimeProvider clock)
{
    /// <summary>How many of a group's documents its detail lists, newest first.</summary>
    public const int MaxListedDocuments = 200;

    /// <summary>A group of the caller's workspace, or 404 for one that is unknown or another workspace's.</summary>
    public async Task<ShareGroup> RequireAsync(Guid workspaceId, Guid groupId, CancellationToken cancellationToken)
    {
        var group = await groups.GetAsync(groupId, cancellationToken);
        return group is not null && group.WorkspaceId == workspaceId ? group : throw new RuleException(404, "Group not found.");
    }

    /// <summary>
    /// 402 <c>limit-reached</c> (<c>limit: guests</c>) when giving every one of <paramref name="userIds"/> a share would
    /// add guests past the workspace's limit. Members and existing guests never count. Call it inside the sharing lock.
    /// </summary>
    public async Task RequireRoomForAsync(Workspace workspace, IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken cancellationToken)
    {
        var plan = workspace.PlanAt(clock);
        if (userIds.Count == 0 || plan.Limit(EntitlementKeys.Limits.Guests) is null)
            return;
        var members = (await workspaces.ListMembersAsync(workspace.Id, cancellationToken)).Select(m => m.UserId).ToHashSet();
        var guests = (await sharing.ListActiveShareUserIdsAsync(workspace.Id, now, cancellationToken))
            .Where(id => !members.Contains(id)).ToHashSet();
        var added = userIds.Distinct().Count(id => !members.Contains(id) && !guests.Contains(id));
        if (added > 0)
            plan.RequireRoom(EntitlementKeys.Limits.Guests, guests.Count + added - 1);
    }

    /// <summary>Gives each of <paramref name="userIds"/> the Group share <paramref name="share"/> holds for them.</summary>
    public async Task AddSharesAsync(DocumentGroupShare share, IEnumerable<Guid> userIds, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var userId in userIds.Distinct())
            await sharing.AddShareAsync(DocumentShare.FromGroup(share, userId, now), cancellationToken);
    }

    /// <summary>Removes the Group shares held for <paramref name="share"/> and returns the people who held one.</summary>
    public async Task<IReadOnlyList<Guid>> RemoveSharesAsync(DocumentGroupShare share, CancellationToken cancellationToken)
    {
        var held = await sharing.ListSharesByGroupShareAsync(share.Id, cancellationToken);
        foreach (var row in held)
            sharing.RemoveShare(row);
        return held.Select(s => s.UserId).Distinct().ToList();
    }

    /// <summary>Sets the access of <paramref name="share"/> and of every Group share held for it.</summary>
    public async Task<IReadOnlyList<Guid>> ChangeAccessAsync(DocumentGroupShare share, ShareAccess access, DateTime now, CancellationToken cancellationToken)
    {
        share.ChangeAccess(access, now);
        var held = await sharing.ListSharesByGroupShareAsync(share.Id, cancellationToken);
        foreach (var row in held)
            row.ChangeAccess(access, now);
        return held.Select(s => s.UserId).Distinct().ToList();
    }

    public async Task<IReadOnlyList<ShareGroupView>> ListViewsAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var list = await groups.ListAsync(workspaceId, cancellationToken);
        if (list.Count == 0)
            return [];
        var memberCounts = await groups.CountMembersAsync(workspaceId, cancellationToken);
        var shareCounts = await groups.CountSharesAsync(workspaceId, cancellationToken);
        var people = await PeopleAsync(list.Select(g => g.CreatedByUserId), cancellationToken);
        return list.Select(g => new ShareGroupView(
                g.Id, g.Name, memberCounts.GetValueOrDefault(g.Id), shareCounts.GetValueOrDefault(g.Id), g.CreatedAt,
                Ref(g.CreatedByUserId, people)))
            .ToList();
    }

    public async Task<ShareGroupView> ViewAsync(ShareGroup group, CancellationToken cancellationToken)
    {
        var members = (await groups.ListMembersAsync(group.Id, cancellationToken)).Count;
        var shares = (await groups.ListSharesForGroupAsync(group.Id, cancellationToken)).Count;
        var people = await PeopleAsync([group.CreatedByUserId], cancellationToken);
        return new ShareGroupView(group.Id, group.Name, members, shares, group.CreatedAt, Ref(group.CreatedByUserId, people));
    }

    /// <param name="hidden">The documents the reader has no access to: left out, also of the count.</param>
    public async Task<ShareGroupDetailView> DetailAsync(
        ShareGroup group, bool canManage, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken)
    {
        var members = await groups.ListMembersAsync(group.Id, cancellationToken);
        var shares = (await groups.ListSharesForGroupAsync(group.Id, cancellationToken)).Where(s => !hidden.Contains(s.DocumentId)).ToList();
        var roles = (await workspaces.ListMembersAsync(group.WorkspaceId, cancellationToken)).ToDictionary(m => m.UserId, m => m.Role);
        var people = await PeopleAsync(members.Select(m => m.UserId).Append(group.CreatedByUserId), cancellationToken);

        var listed = shares.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id).Take(MaxListedDocuments).ToList();
        var byId = listed.Count == 0 ? new Dictionary<Guid, Document>()
            : (await documents.GetByIdsAsync(listed.Select(s => s.DocumentId).ToList(), cancellationToken)).ToDictionary(d => d.Id);

        return new ShareGroupDetailView(
            group.Id,
            group.Name,
            group.CreatedAt,
            Ref(group.CreatedByUserId, people),
            canManage,
            members
                .Select(m => MemberView(m, roles.TryGetValue(m.UserId, out var role) ? role : null, people))
                .OrderBy(m => m.User.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.User.Id)
                .ToList(),
            shares.Count,
            listed.Where(s => byId.ContainsKey(s.DocumentId))
                .Select(s => new GroupDocumentView(s.Id, s.DocumentId, byId[s.DocumentId].Title, s.Access, byId[s.DocumentId].IsTrashed, s.CreatedAt))
                .ToList());
    }

    public async Task<ShareGroupMemberView> MemberViewAsync(ShareGroupMember member, CancellationToken cancellationToken)
    {
        var role = (await workspaces.GetMemberAsync(member.WorkspaceId, member.UserId, cancellationToken))?.Role;
        return MemberView(member, role, await PeopleAsync([member.UserId], cancellationToken));
    }

    /// <summary>The share dialog's rows for these group shares, with each group's name and member count now.</summary>
    public async Task<IReadOnlyList<DocumentGroupShareView>> ShareViewsAsync(
        Guid workspaceId, IReadOnlyCollection<DocumentGroupShare> shares, CancellationToken cancellationToken)
    {
        if (shares.Count == 0)
            return [];
        var byId = (await groups.ListAsync(workspaceId, cancellationToken)).ToDictionary(g => g.Id);
        var counts = await groups.CountMembersAsync(workspaceId, cancellationToken);
        var people = await PeopleAsync(shares.Select(s => s.CreatedByUserId), cancellationToken);
        return shares.Where(s => byId.ContainsKey(s.GroupId))
            .Select(s => new DocumentGroupShareView(
                s.Id, new ShareGroupRef(s.GroupId, byId[s.GroupId].Name, counts.GetValueOrDefault(s.GroupId)), s.Access, s.CreatedAt,
                Ref(s.CreatedByUserId, people)))
            .ToList();
    }

    public async Task<DocumentGroupShareView> ShareViewAsync(DocumentGroupShare share, CancellationToken cancellationToken) =>
        (await ShareViewsAsync(share.WorkspaceId, [share], cancellationToken)).Single();

    private static ShareGroupMemberView MemberView(ShareGroupMember member, WorkspaceRole? role, IReadOnlyDictionary<Guid, User> people) =>
        new(people.TryGetValue(member.UserId, out var user) ? UserRef.From(user) : UserRef.Unknown(member.UserId),
            role is not null, role, member.AddedAt);

    private static UserRef Ref(Guid id, IReadOnlyDictionary<Guid, User> people) =>
        people.TryGetValue(id, out var user) ? UserRef.From(user) : UserRef.Unknown(id);

    private async Task<IReadOnlyDictionary<Guid, User>> PeopleAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return wanted.Count == 0
            ? new Dictionary<Guid, User>()
            : (await users.GetByIdsAsync(wanted, cancellationToken)).ToDictionary(u => u.Id);
    }
}
