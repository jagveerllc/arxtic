using Arxtic.Domain.Projects;
using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Authorization;

/// <inheritdoc />
public class AccessControlService : IAccessControlService
{
    private readonly IProjectRepository _projectRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ILogger<AccessControlService> _logger;

    public AccessControlService(
        IProjectRepository projectRepository,
        IWorkspaceRepository workspaceRepository,
        ILogger<AccessControlService> logger)
    {
        _projectRepository = projectRepository;
        _workspaceRepository = workspaceRepository;
        _logger = logger;
    }

    public async Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default)
    {
        var workspace = await _workspaceRepository.GetBySlugAsync(slug, cancellationToken);
        return workspace is null ? null : await MembershipAsync(userId, workspace, cancellationToken);
    }

    public async Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        return workspace is null ? null : await MembershipAsync(userId, workspace, cancellationToken);
    }

    public async Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default)
    {
        var project = await _projectRepository.GetByIdAsync(projectId, cancellationToken);
        if (project is null)
        {
            _logger.LogDebug("Project {ProjectId} not found for access check", projectId);
            return null;
        }

        var membership = await GetMembershipAsync(userId, project.WorkspaceId, cancellationToken);
        if (membership is null)
        {
            _logger.LogDebug("User {UserId} is not a member of workspace {WorkspaceId}", userId, project.WorkspaceId);
            return null;
        }

        return new ProjectMembership(project, membership.Workspace, membership.Role);
    }

    private async Task<WorkspaceMembership?> MembershipAsync(Guid userId, Workspace workspace, CancellationToken cancellationToken)
    {
        if (workspace.IsDeleted)
            return null;
        var member = await _workspaceRepository.GetMemberAsync(workspace.Id, userId, cancellationToken);
        return member is null ? null : new WorkspaceMembership(workspace, member.Role);
    }
}
