using Arxtic.Application.Authorization;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Sources.Commands;

/// <summary>
/// <c>POST …/sources/{id}/check</c>, "Check now" (CONTRACTS C32): Edit only. A Manual request, so it's made even when
/// no section reads the source, or its last check failed.
/// </summary>
public sealed record RequestSourceCheckCommand(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest<CheckRequestResult>;

public sealed class RequestSourceCheckCommandValidator : AbstractValidator<RequestSourceCheckCommand>
{
    public RequestSourceCheckCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class RequestSourceCheckCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    ISourceRepository sources,
    ISourceCheckRequests checks) : IRequestHandler<RequestSourceCheckCommand, CheckRequestResult>
{
    public async Task<CheckRequestResult> Handle(RequestSourceCheckCommand request, CancellationToken cancellationToken)
    {
        var (user, _) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.RequesterSub, request.ProjectId, WorkspacePermission.EditContent, cancellationToken);
        var source = await sources.GetByIdAsync(request.SourceId, cancellationToken);
        if (source is null || source.ProjectId != request.ProjectId)
            throw new RuleException(404, "Source not found.");
        return await checks.RequestAsync(source.Id, TriggerType.Manual, user.Id, cancellationToken);
    }
}
