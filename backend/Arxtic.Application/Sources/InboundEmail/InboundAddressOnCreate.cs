using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// Gives every new InboundEmail source its address (CONTRACTS C40.1), whoever creates it: the sources route, a
/// template, or anything else that sends <see cref="CreateSourceCommand"/>. Before the source exists, it refuses one
/// while inbound email is off (400); if the address can't be stored after all, the new source is deleted again, so no source is left without an address.
/// Other connectors pass straight through.
/// </summary>
public sealed class InboundAddressOnCreate(
    InboundAddresses addresses,
    ISourceRepository sources,
    IOptions<InboundEmailOptions> options,
    ILogger<InboundAddressOnCreate> logger) : IPipelineBehavior<CreateSourceCommand, Source>
{
    public const string OffMessage = "Inbound email isn't set up on this server.";

    public async Task<Source> Handle(CreateSourceCommand request, RequestHandlerDelegate<Source> next, CancellationToken cancellationToken)
    {
        if (request.ConnectorType != ConnectorType.InboundEmail)
            return await next();

        if (!options.Value.Enabled)
            throw new ValidationException([new ValidationFailure(nameof(CreateSourceCommand.ConnectorType), OffMessage)]);

        var source = await next();
        try
        {
            await addresses.AssignAsync(source.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError("Source {SourceId} got no inbound address ({Error}); it's deleted again", source.Id, ex.GetType().Name);
            try
            {
                await sources.DeleteAsync(source, CancellationToken.None);
                await sources.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception cleanup)
            {
                logger.LogError("Deleting source {SourceId} failed ({Error}); rotating its address gives it one", source.Id, cleanup.GetType().Name);
            }
            throw;
        }
        return source;
    }
}
