using Arxtic.Application.Authorization;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arxtic.Application.Projects.Queries;

public sealed record GetProjectByIdQuery(Guid ProjectId, string Sub) : IRequest<Project?>;

public sealed class GetProjectByIdQueryValidator : AbstractValidator<GetProjectByIdQuery>
{
    public GetProjectByIdQueryValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
        RuleFor(x => x.Sub).NotEmpty().WithMessage("User sub is required");
    }
}

public sealed class GetProjectByIdQueryHandler(
    IUserRepository userRepository,
    IProjectRepository projectRepository,
    IAccessControlService accessControlService,
    ILogger<GetProjectByIdQueryHandler> logger) : IRequestHandler<GetProjectByIdQuery, Project?>
{
    public async Task<Project?> Handle(GetProjectByIdQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetBySubAsync(request.Sub, cancellationToken);
        if (user is null)
            return null;

        var canAccess = await accessControlService.CanAccessProjectAsync(user.Id, request.ProjectId, cancellationToken);
        if (!canAccess)
        {
            logger.LogDebug("User {UserId} does not have access to project {ProjectId}", user.Id, request.ProjectId);
            return null;
        }

        return await projectRepository.GetByIdAsync(request.ProjectId, cancellationToken);
    }
}
