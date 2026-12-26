using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Workspaces.Queries;

/// <summary>The caller's workspaces with their role and entitlements: personal first, then teams by name.</summary>
public sealed record ListMyWorkspacesQuery(string Sub) : IRequest<IReadOnlyList<WorkspaceView>>;

public sealed class ListMyWorkspacesQueryHandler(
    IUserRepository users,
    IWorkspaceRepository workspaces,
    TimeProvider clock) : IRequestHandler<ListMyWorkspacesQuery, IReadOnlyList<WorkspaceView>>
{
    public async Task<IReadOnlyList<WorkspaceView>> Handle(ListMyWorkspacesQuery request, CancellationToken cancellationToken)
    {
        var user = await users.RequireAsync(request.Sub, cancellationToken);

        var memberships = await workspaces.ListForUserAsync(user.Id, cancellationToken);
        return WorkspaceView.Sorted(memberships.Select(m =>
            WorkspaceView.From(m.Workspace, m.Role, m.Workspace.PlanAt(clock))));
    }
}
