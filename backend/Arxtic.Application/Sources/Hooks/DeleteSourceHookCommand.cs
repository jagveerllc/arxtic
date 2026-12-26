using Arxtic.Domain.Sources;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Hooks;

/// <summary><c>DELETE …/sources/{id}/hook</c> (CONTRACTS C34.2): the hook stops at once. 404 when there's none.</summary>
public sealed record DeleteSourceHookCommand(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest;

public sealed class DeleteSourceHookCommandValidator : AbstractValidator<DeleteSourceHookCommand>
{
    public DeleteSourceHookCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class DeleteSourceHookCommandHandler(
    SourceHookAccess access,
    ISourceHookStore hooks,
    ILogger<DeleteSourceHookCommandHandler> logger) : IRequestHandler<DeleteSourceHookCommand>
{
    public async Task Handle(DeleteSourceHookCommand request, CancellationToken cancellationToken)
    {
        var (_, source) = await access.RequireAsync(request.RequesterSub, request.ProjectId, request.SourceId, cancellationToken);
        if (await hooks.GetBySourceAsync(source.Id, cancellationToken) is null)
            throw new RuleException(404, "This source has no hook.");
        await hooks.DeleteAsync(source.Id, cancellationToken);
        logger.LogInformation("Hook of source {SourceId} deleted", source.Id);
    }
}
