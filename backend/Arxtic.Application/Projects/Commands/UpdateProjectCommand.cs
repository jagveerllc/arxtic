using Arxtic.Application.Authorization;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Projects.Commands;

/// <summary>Renames a project or changes its description (any role that may edit content).</summary>
public sealed record UpdateProjectCommand(
    string Sub,
    Guid ProjectId,
    string Name,
    string? Description) : IRequest<Project>;

public sealed class UpdateProjectCommandValidator : AbstractValidator<UpdateProjectCommand>
{
    public UpdateProjectCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty().WithMessage("User sub is required");
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
        RuleFor(x => x.Name).NotEmpty().WithMessage("Project name is required")
            .MaximumLength(200).WithMessage("Project name must be 200 characters or less");
        RuleFor(x => x.Description).MaximumLength(2000)
            .WithMessage("Project description must be 2000 characters or less")
            .When(x => x.Description is not null);
    }
}

public sealed class UpdateProjectCommandHandler(
    IUserRepository userRepository,
    IProjectRepository projectRepository,
    IAccessControlService accessControlService,
    ILogger<UpdateProjectCommandHandler> logger) : IRequestHandler<UpdateProjectCommand, Project>
{
    public async Task<Project> Handle(UpdateProjectCommand request, CancellationToken cancellationToken)
    {
        var (user, access) = await ProjectAccess.RequireMembershipAsync(
            userRepository, accessControlService, request.Sub, request.ProjectId,
            WorkspacePermission.EditContent, cancellationToken);
        var project = access.Project;

        project.UpdateName(request.Name);
        project.UpdateDescription(request.Description);
        await projectRepository.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Updated project {ProjectId} by user {UserId}", project.Id, user.Id);
        return project;
    }
}
