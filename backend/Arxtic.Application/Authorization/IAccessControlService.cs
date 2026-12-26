using Arxtic.Domain.Projects;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Authorization;

/// <summary>A project, its workspace and the caller's role there.</summary>
public sealed record ProjectMembership(Project Project, Workspace Workspace, WorkspaceRole Role);

/// <summary>
/// Who may see and change what. Content belongs to a workspace and every member of it can see it; what they may
/// change follows their role (<see cref="WorkspacePermissions"/>). Deleted workspaces and their content are hidden.
/// </summary>
public interface IAccessControlService
{
    /// <summary>The caller's membership of the (not deleted) workspace with this slug, or null.</summary>
    Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default);

    /// <summary>The caller's membership of the (not deleted) workspace, or null.</summary>
    Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>The project with the caller's role in its workspace, or null when they can't see it.</summary>
    Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>Any member of the project's workspace, Viewers included.</summary>
    async Task<bool> CanAccessProjectAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
        await GetProjectAccessAsync(userId, projectId, cancellationToken) is not null;

    /// <summary>Members with a role that may edit content (not Viewers).</summary>
    async Task<bool> CanEditProjectAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
        await GetProjectAccessAsync(userId, projectId, cancellationToken) is { } access &&
        WorkspacePermissions.CanEditContent(access.Role);
}
