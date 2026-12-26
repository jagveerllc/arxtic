using Arxtic.Application.Authorization;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR;

namespace Arxtic.Application.Sources.Queries;

/// <summary>
/// Every source of the workspace's projects, archived projects' included, each with its project: the Sources page, in
/// one request. Most recently changed first; sources that never changed after those, by name.
/// </summary>
public sealed record ListWorkspaceSourcesQuery(string Sub, string WorkspaceSlug) : IRequest<WorkspaceSources>;

/// <summary>The caller's <paramref name="Role"/> decides what the response may show (an Email source's address).</summary>
public sealed record WorkspaceSources(WorkspaceRole Role, IReadOnlyList<WorkspaceSource> Items);

public sealed record WorkspaceSource(Source Source, Project Project);

public sealed class ListWorkspaceSourcesQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    ISourceRepository sources) : IRequestHandler<ListWorkspaceSourcesQuery, WorkspaceSources>
{
    public async Task<WorkspaceSources> Handle(ListWorkspaceSourcesQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);

        var byId = (await projects.ListByWorkspaceAsync(caller.Workspace.Id, cancellationToken)).ToDictionary(p => p.Id);
        if (byId.Count == 0)
            return new WorkspaceSources(caller.Role, []);

        var items = (await sources.ListByProjectsAsync(byId.Keys, cancellationToken))
            .Where(s => byId.ContainsKey(s.ProjectId))
            .Select(s => new WorkspaceSource(s, byId[s.ProjectId]))
            .OrderByDescending(i => i.Source.LastChangedAt.HasValue)
            .ThenByDescending(i => i.Source.LastChangedAt)
            .ThenBy(i => i.Source.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Source.Id)
            .ToList();
        return new WorkspaceSources(caller.Role, items);
    }
}
