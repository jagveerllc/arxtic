using Arxtic.Application.Authorization;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Commands;

public sealed record DeleteSourceCommand(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest;

public sealed class DeleteSourceCommandValidator : AbstractValidator<DeleteSourceCommand>
{
    public DeleteSourceCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class DeleteSourceCommandHandler(
    ISourceRepository sourceRepository,
    IUserRepository userRepository,
    IAccessControlService accessControlService,
    ILogger<DeleteSourceCommandHandler> logger) : IRequestHandler<DeleteSourceCommand>
{
    public async Task Handle(DeleteSourceCommand request, CancellationToken cancellationToken)
    {
        var source = await ProjectAccess.RequireSourceAsync(
            userRepository,
            accessControlService,
            sourceRepository,
            request.RequesterSub,
            request.ProjectId,
            request.SourceId,
            cancellationToken, WorkspacePermission.EditContent);

        await sourceRepository.DeleteAsync(source, cancellationToken);
        await sourceRepository.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Deleted source {SourceId}", request.SourceId);
    }
}
