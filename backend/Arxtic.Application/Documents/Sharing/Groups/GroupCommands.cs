using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Sharing.Groups;

/// <summary>The workspace's groups by name (CONTRACTS C16.8 <c>GET groups</c>), for members who can share (Members and above).</summary>
public sealed record ListShareGroupsQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<ShareGroupView>>;

public sealed class ListShareGroupsQueryValidator : AbstractValidator<ListShareGroupsQuery>
{
    public ListShareGroupsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ListShareGroupsQueryHandler(
    IUserRepository users, IAccessControlService access, GroupSharing groups)
    : IRequestHandler<ListShareGroupsQuery, IReadOnlyList<ShareGroupView>>
{
    public async Task<IReadOnlyList<ShareGroupView>> Handle(ListShareGroupsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        return await groups.ListViewsAsync(caller.Workspace.Id, cancellationToken);
    }
}

/// <summary>One group with its members and the documents the caller has access to (C16.8 <c>GET groups/{id}</c>), for Members and above.</summary>
public sealed record GetShareGroupQuery(string Sub, string WorkspaceSlug, Guid GroupId) : IRequest<ShareGroupDetailView>;

public sealed class GetShareGroupQueryValidator : AbstractValidator<GetShareGroupQuery>
{
    public GetShareGroupQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
    }
}

public sealed class GetShareGroupQueryHandler(
    IUserRepository users, IAccessControlService access, DocumentShareGrants shares, GroupSharing groups)
    : IRequestHandler<GetShareGroupQuery, ShareGroupDetailView>
{
    public async Task<ShareGroupDetailView> Handle(GetShareGroupQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);
        return await groups.DetailAsync(
            group, caller.Role.Allows(WorkspacePermission.ManageMembers), await shares.HiddenFromAsync(caller, cancellationToken), cancellationToken);
    }
}

/// <summary>
/// Creates a group (C16.8 <c>POST groups {name}</c>), for Owners and Admins. The name is trimmed and kept on one line,
/// 1 to 64 characters, unique in the workspace ignoring case (409 <c>group-name-taken</c>); a workspace has at most
/// <see cref="ShareGroup.MaxPerWorkspace"/> groups (409).
/// </summary>
public sealed record CreateShareGroupCommand(string Sub, string WorkspaceSlug, string Name) : IRequest<ShareGroupView>;

public sealed class CreateShareGroupCommandValidator : AbstractValidator<CreateShareGroupCommand>
{
    public CreateShareGroupCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Name).Must(GroupNames.Valid).WithMessage(GroupNames.Message);
    }
}

public sealed class CreateShareGroupCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<CreateShareGroupCommand, ShareGroupView>
{
    public async Task<ShareGroupView> Handle(CreateShareGroupCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = new ShareGroup(caller.Workspace.Id, request.Name, caller.User.Id, time.GetUtcNow().UtcDateTime);
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            if ((await repository.ListAsync(caller.Workspace.Id, ct)).Count >= ShareGroup.MaxPerWorkspace)
                throw new ConflictException($"A workspace can have up to {ShareGroup.MaxPerWorkspace} groups. Delete one first.");
            if (await repository.GetByNameKeyAsync(caller.Workspace.Id, group.NameKey, ct) is not null)
                throw new GroupNameTakenException();
            await repository.AddAsync(group, ct);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupCreated, caller.User.Id) { Subject = group.Name }, cancellationToken);
        return await groups.ViewAsync(group, cancellationToken);
    }
}

/// <summary>Renames a group (C16.8 <c>PUT groups/{id} {name}</c>), for Owners and Admins, with the same rules as creating one.</summary>
public sealed record RenameShareGroupCommand(string Sub, string WorkspaceSlug, Guid GroupId, string Name) : IRequest<ShareGroupView>;

public sealed class RenameShareGroupCommandValidator : AbstractValidator<RenameShareGroupCommand>
{
    public RenameShareGroupCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.Name).Must(GroupNames.Valid).WithMessage(GroupNames.Message);
    }
}

public sealed class RenameShareGroupCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<RenameShareGroupCommand, ShareGroupView>
{
    public async Task<ShareGroupView> Handle(RenameShareGroupCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);
        var previous = group.Name;
        var name = ShareGroup.Normalize(request.Name);
        if (name == previous)
            return await groups.ViewAsync(group, cancellationToken);

        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            if (await repository.GetByNameKeyAsync(caller.Workspace.Id, ShareGroup.KeyOf(name), ct) is { } other && other.Id != group.Id)
                throw new GroupNameTakenException();
            group.Rename(name, time.GetUtcNow().UtcDateTime);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupRenamed, caller.User.Id)
        {
            Subject = group.Name,
            From = previous,
            To = group.Name
        }, cancellationToken);
        return await groups.ViewAsync(group, cancellationToken);
    }
}

/// <summary>
/// Deletes a group (C16.8 <c>DELETE groups/{id}</c>), for Owners and Admins: its members and every share it gave go
/// with it, and the people who held one are disconnected from those documents (C16.7).
/// </summary>
public sealed record DeleteShareGroupCommand(string Sub, string WorkspaceSlug, Guid GroupId) : IRequest;

public sealed class DeleteShareGroupCommandValidator : AbstractValidator<DeleteShareGroupCommand>
{
    public DeleteShareGroupCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
    }
}

public sealed class DeleteShareGroupCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<DeleteShareGroupCommand>
{
    public async Task Handle(DeleteShareGroupCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);

        var ended = new List<(Guid DocumentId, IReadOnlyList<Guid> UserIds)>();
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            ended.Clear();
            foreach (var share in await repository.ListSharesForGroupAsync(group.Id, ct))
            {
                ended.Add((share.DocumentId, await groups.RemoveSharesAsync(share, ct)));
                repository.RemoveShare(share);
            }
            foreach (var member in await repository.ListMembersAsync(group.Id, ct))
                repository.RemoveMember(member);
            repository.Remove(group);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        var now = time.GetUtcNow();
        foreach (var (documentId, userIds) in ended)
            await revocations.DisconnectUsersAsync(documentId, userIds, now);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupDeleted, caller.User.Id) { Subject = group.Name }, cancellationToken);
    }
}

/// <summary>
/// Adds a person to a group (C16.8 <c>PUT groups/{id}/members/{userId}</c>), for Owners and Admins: anyone with an
/// account, members and guests alike. They get a share of every document the group is shared with; one who would be a
/// new guest past the workspace's <c>guests</c> limit is 402. A group has at most <see cref="ShareGroup.MaxMembers"/>
/// members (409). Adding someone already in it changes nothing.
/// </summary>
public sealed record AddShareGroupMemberCommand(string Sub, string WorkspaceSlug, Guid GroupId, Guid UserId) : IRequest<ShareGroupMemberView>;

public sealed class AddShareGroupMemberCommandValidator : AbstractValidator<AddShareGroupMemberCommand>
{
    public AddShareGroupMemberCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
    }
}

public sealed class AddShareGroupMemberCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<AddShareGroupMemberCommand, ShareGroupMemberView>
{
    public async Task<ShareGroupMemberView> Handle(AddShareGroupMemberCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);
        var target = await users.GetByIdAsync(request.UserId, cancellationToken) ?? throw new RuleException(404, "User not found.");

        ShareGroupMember? member = null;
        var added = false;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            member = await repository.GetMemberAsync(group.Id, target.Id, ct);
            if (member is not null)
                return;
            if ((await repository.ListMembersAsync(group.Id, ct)).Count >= ShareGroup.MaxMembers)
                throw new ConflictException($"A group can have up to {ShareGroup.MaxMembers} people.");
            var now = time.GetUtcNow().UtcDateTime;
            var shares = await repository.ListSharesForGroupAsync(group.Id, ct);
            if (shares.Count > 0)
                await groups.RequireRoomForAsync(caller.Workspace, [target.Id], now, ct);
            member = new ShareGroupMember(group, target.Id, now);
            await repository.AddMemberAsync(member, ct);
            foreach (var share in shares)
                await groups.AddSharesAsync(share, [target.Id], now, ct);
            await sharing.SaveChangesAsync(ct);
            added = true;
        }, cancellationToken);

        if (added)
            await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupMemberAdded, caller.User.Id)
            {
                PersonUserId = target.Id,
                Subject = group.Name
            }, cancellationToken);
        return await groups.MemberViewAsync(member!, cancellationToken);
    }
}

/// <summary>
/// Takes a person out of a group (C16.8 <c>DELETE groups/{id}/members/{userId}</c>), for Owners and Admins: the shares
/// the group gave them go, and they are disconnected from those documents (C16.7). 404 for someone not in it.
/// </summary>
public sealed record RemoveShareGroupMemberCommand(string Sub, string WorkspaceSlug, Guid GroupId, Guid UserId) : IRequest;

public sealed class RemoveShareGroupMemberCommandValidator : AbstractValidator<RemoveShareGroupMemberCommand>
{
    public RemoveShareGroupMemberCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
    }
}

public sealed class RemoveShareGroupMemberCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<RemoveShareGroupMemberCommand>
{
    public async Task Handle(RemoveShareGroupMemberCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);

        var documentIds = new List<Guid>();
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            documentIds.Clear();
            var member = await repository.GetMemberAsync(group.Id, request.UserId, ct) ?? throw new RuleException(404, "Not in this group.");
            var shares = await repository.ListSharesForGroupAsync(group.Id, ct);
            foreach (var row in await sharing.ListSharesByGroupSharesAsync(shares.Select(s => s.Id).ToList(), ct))
            {
                if (row.UserId != request.UserId)
                    continue;
                sharing.RemoveShare(row);
                documentIds.Add(row.DocumentId);
            }
            repository.RemoveMember(member);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        var now = time.GetUtcNow();
        foreach (var documentId in documentIds.Distinct())
            await revocations.DisconnectUserAsync(documentId, request.UserId, now);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupMemberRemoved, caller.User.Id)
        {
            PersonUserId = request.UserId,
            Subject = group.Name
        }, cancellationToken);
    }
}

/// <summary>
/// People who could join a group (C16.8 <c>GET groups/{id}/candidates?q=</c>), for Owners and Admins: the workspace's
/// members and guests whose name or handle starts with <see cref="Q"/>, plus at most one person matched exactly by
/// <c>@handle</c> or a verified email, as for share candidates (C16.4). People already in the group are left out.
/// </summary>
public sealed record GroupCandidatesQuery(string Sub, string WorkspaceSlug, Guid GroupId, string Q) : IRequest<IReadOnlyList<GroupCandidateView>>;

public sealed class GroupCandidatesQueryValidator : AbstractValidator<GroupCandidatesQuery>
{
    public GroupCandidatesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.Q).Must(q => q.Trim().Length is >= ShareCandidatesQueryHandler.MinQueryLength and <= 256)
            .WithMessage($"q must be {ShareCandidatesQueryHandler.MinQueryLength} to 256 characters.");
    }
}

public sealed class GroupCandidatesQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IShareGroupRepository repository,
    IWorkspaceRepository workspaces,
    SharingGuests guests,
    GroupSharing groups,
    TimeProvider time) : IRequestHandler<GroupCandidatesQuery, IReadOnlyList<GroupCandidateView>>
{
    /// <summary>The most people one search returns by prefix.</summary>
    public const int MaxMatches = 20;

    public async Task<IReadOnlyList<GroupCandidateView>> Handle(GroupCandidatesQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);
        var q = request.Q.Trim();

        var inGroup = (await repository.ListMembersAsync(group.Id, cancellationToken)).Select(m => m.UserId).ToHashSet();
        var roles = (await workspaces.ListMembersAsync(caller.Workspace.Id, cancellationToken)).ToDictionary(m => m.UserId, m => m.Role);
        var known = roles.Keys.Concat(await guests.ListAsync(caller.Workspace.Id, time.GetUtcNow().UtcDateTime, cancellationToken))
            .Where(id => !inGroup.Contains(id)).Distinct().ToList();
        var people = known.Count == 0 ? [] : await users.GetByIdsAsync(known, cancellationToken);

        var found = people
            .Where(u => ShareCandidatesQueryHandler.StartsWith(u.DisplayName, q))
            .OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id)
            .Take(MaxMatches)
            .ToList();
        if (await ShareCandidatesQueryHandler.ExactMatchAsync(users, q, cancellationToken) is { } exact
            && !inGroup.Contains(exact.Id) && found.All(u => u.Id != exact.Id))
            found.Add(exact);

        return found
            .Select(u =>
            {
                WorkspaceRole? role = roles.TryGetValue(u.Id, out var r) ? r : null;
                return new GroupCandidateView(u.Id, u.DisplayName, role is not null, role);
            })
            .ToList();
    }
}

/// <summary>A group's name: 1 to <see cref="ShareGroup.MaxNameLength"/> characters once trimmed onto one line.</summary>
public static class GroupNames
{
    public static readonly string Message = $"A group's name is 1 to {ShareGroup.MaxNameLength} characters.";

    public static bool Valid(string? name) => ShareGroup.Normalize(name ?? string.Empty).Length is >= 1 and <= ShareGroup.MaxNameLength;
}
