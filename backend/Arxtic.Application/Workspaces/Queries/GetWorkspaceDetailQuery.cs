using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR;

namespace Arxtic.Application.Workspaces.Queries;

/// <summary>
/// A workspace and its members who have signed in to this app, for pickers and names. Accounts has the full list.
/// </summary>
public sealed record GetWorkspaceDetailQuery(string Sub, string Slug) : IRequest<WorkspaceDetail>;

public sealed record WorkspaceDetail(
    WorkspaceView Workspace,
    IReadOnlyList<MemberView> Members);

public sealed class GetWorkspaceDetailQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IWorkspaceRepository workspaces,
    TimeProvider clock) : IRequestHandler<GetWorkspaceDetailQuery, WorkspaceDetail>
{
    public async Task<WorkspaceDetail> Handle(GetWorkspaceDetailQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.Slug, WorkspacePermission.Read, cancellationToken);

        var members = await workspaces.ListMembersAsync(caller.Workspace.Id, cancellationToken);
        var profiles = (await users.GetByIdsAsync(members.Select(m => m.UserId), cancellationToken)).ToDictionary(u => u.Id);

        var memberViews = members
            .Select(m => MemberView.From(m, profiles.GetValueOrDefault(m.UserId)))
            .OrderBy(m => m.Role)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new WorkspaceDetail(
            WorkspaceView.From(caller.Workspace, caller.Role, caller.Workspace.PlanAt(clock)),
            memberViews);
    }
}
