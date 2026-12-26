using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Projects.Commands;

/// <summary>
/// Archives or unarchives a project (any role that may edit content). Archived projects don't count toward the
/// <c>projects</c> limit, so unarchiving one is refused with 402 <c>limit-reached</c> when the workspace is full.
/// </summary>
public sealed record ArchiveProjectCommand(
    string Sub,
    Guid ProjectId,
    bool Archive) : IRequest<Project>;

public sealed class ArchiveProjectCommandValidator : AbstractValidator<ArchiveProjectCommand>
{
    public ArchiveProjectCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty().WithMessage("User sub is required");
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
    }
}

public sealed class ArchiveProjectCommandHandler(
    IUserRepository userRepository,
    IProjectRepository projectRepository,
    IAccessControlService accessControlService,
    TimeProvider clock,
    ILogger<ArchiveProjectCommandHandler> logger) : IRequestHandler<ArchiveProjectCommand, Project>
{
    public async Task<Project> Handle(ArchiveProjectCommand request, CancellationToken cancellationToken)
    {
        var (user, access) = await ProjectAccess.RequireMembershipAsync(
            userRepository, accessControlService, request.Sub, request.ProjectId,
            WorkspacePermission.EditContent, cancellationToken);
        var project = access.Project;

        if (request.Archive)
        {
            project.Archive();
            await projectRepository.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Archived project {ProjectId} by user {UserId}", project.Id, user.Id);
        }
        else if (project.ArchivedAt is not null)
        {
            var plan = access.Workspace.PlanAt(clock);
            // Locked per workspace, like creating, so concurrent unarchives can't pass the projects limit.
            await projectRepository.ExecuteLockedAsync(project.WorkspaceId, async ct =>
            {
                plan.RequireRoom(
                    EntitlementKeys.Limits.Projects,
                    await projectRepository.CountNonArchivedByWorkspaceAsync(project.WorkspaceId, ct));
                project.Unarchive();
                await projectRepository.SaveChangesAsync(ct);
            }, cancellationToken);
            logger.LogInformation("Unarchived project {ProjectId} by user {UserId}", project.Id, user.Id);
        }

        return project;
    }
}
