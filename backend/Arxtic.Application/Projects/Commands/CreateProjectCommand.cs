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
/// Creates a project in a workspace (any role that may edit content). Refused with 402 <c>limit-reached</c> when
/// the workspace is at its <c>projects</c> limit (non-archived projects).
/// </summary>
public sealed record CreateProjectCommand(
    string Sub,
    string WorkspaceSlug,
    string Name,
    string? Description) : IRequest<Project>;

public sealed class CreateProjectCommandValidator : AbstractValidator<CreateProjectCommand>
{
    public CreateProjectCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty().WithMessage("User sub is required");
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().WithMessage("Project name is required")
            .MaximumLength(200).WithMessage("Project name must be 200 characters or less");
        RuleFor(x => x.Description).MaximumLength(2000)
            .WithMessage("Project description must be 2000 characters or less")
            .When(x => x.Description is not null);
    }
}

public sealed class CreateProjectCommandHandler(
    IUserRepository userRepository,
    IProjectRepository projectRepository,
    IAccessControlService accessControlService,
    TimeProvider clock,
    ILogger<CreateProjectCommandHandler> logger) : IRequestHandler<CreateProjectCommand, Project>
{
    public async Task<Project> Handle(CreateProjectCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            userRepository, accessControlService, request.Sub, request.WorkspaceSlug,
            WorkspacePermission.EditContent, cancellationToken);

        var plan = caller.Workspace.PlanAt(clock);
        var project = new Project(request.Name, caller.Workspace.Id, caller.User.Id, request.Description);
        var added = false;

        // Locked per workspace, so concurrent creates can't pass the projects limit together.
        await projectRepository.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            plan.RequireRoom(
                EntitlementKeys.Limits.Projects,
                await projectRepository.CountNonArchivedByWorkspaceAsync(caller.Workspace.Id, ct));
            if (!added)
            {
                await projectRepository.AddAsync(project, ct);
                added = true;
            }
            await projectRepository.SaveChangesAsync(ct);
        }, cancellationToken);

        logger.LogInformation(
            "Created project {ProjectId} in workspace {WorkspaceId} by user {UserId}",
            project.Id, caller.Workspace.Id, caller.User.Id);
        return project;
    }
}
