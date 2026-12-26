using Arxtic.Application.Authorization;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR;

namespace Arxtic.Application.Projects.Queries;

/// <summary>The workspace's projects, newest first, archived ones included.</summary>
public sealed record ListWorkspaceProjectsQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<Project>>;

public sealed class ListWorkspaceProjectsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects) : IRequestHandler<ListWorkspaceProjectsQuery, IReadOnlyList<Project>>
{
    public async Task<IReadOnlyList<Project>> Handle(ListWorkspaceProjectsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        return await projects.ListByWorkspaceAsync(caller.Workspace.Id, cancellationToken);
    }
}
