using Arxtic.Application.Authorization;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// <c>POST …/sources/{id}/inbound-address/rotate</c> (CONTRACTS C40.1, Edit): a new address, and the old one stops at
/// once. A source without an address (its creation was interrupted) gets its first one. 404 while inbound email is off
/// and for a source that isn't InboundEmail.
/// </summary>
public sealed record RotateInboundAddressCommand(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest<string>;

public sealed class RotateInboundAddressCommandValidator : AbstractValidator<RotateInboundAddressCommand>
{
    public RotateInboundAddressCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class RotateInboundAddressCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    ISourceRepository sources,
    InboundAddresses addresses,
    IOptions<InboundEmailOptions> options) : IRequestHandler<RotateInboundAddressCommand, string>
{
    public async Task<string> Handle(RotateInboundAddressCommand request, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
            throw new InboundEmailOffException();
        var source = await ProjectAccess.RequireSourceAsync(users, access, sources, request.RequesterSub, request.ProjectId,
            request.SourceId, cancellationToken, WorkspacePermission.EditContent);
        if (source.ConnectorType != ConnectorType.InboundEmail)
            throw new RuleException(404, "This source has no inbound address.");
        return await addresses.AssignAsync(source.Id, cancellationToken);
    }
}
