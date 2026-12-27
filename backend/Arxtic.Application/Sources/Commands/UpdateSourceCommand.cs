using System.Text;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Commands;

/// <summary>
/// Renames a source and replaces its connection settings. Secret keys the new settings leave out (the API never
/// returns them) keep their stored values while the settings point at the same place; send one empty to remove it.
/// Pointing them elsewhere without sending the secrets again is 400 <c>secret-required</c>. Changed settings make
/// the source due for a full check at once. A null <paramref name="CheckInterval"/> keeps the current interval.
/// </summary>
public sealed record UpdateSourceCommand(
    Guid ProjectId,
    Guid SourceId,
    string Name,
    string? ConnectionConfig,
    string RequesterSub,
    CheckInterval? CheckInterval = null) : IRequest<Source>;

public sealed class UpdateSourceCommandValidator : AbstractValidator<UpdateSourceCommand>
{
    public UpdateSourceCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.CheckInterval).IsInEnum();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class UpdateSourceCommandHandler(
    ISourceRepository sourceRepository,
    ISourceSnapshotRepository snapshotRepository,
    IConnectorFactory connectorFactory,
    IUserRepository userRepository,
    IAccessControlService accessControlService,
    AppSecret app,
    WorkspaceStorage storage,
    IOptions<SourcesOptions> options,
    TimeProvider time,
    ILogger<UpdateSourceCommandHandler> logger) : IRequestHandler<UpdateSourceCommand, Source>
{
    public async Task<Source> Handle(UpdateSourceCommand request, CancellationToken cancellationToken)
    {
        var (_, access) = await ProjectAccess.RequireMembershipAsync(
            userRepository, accessControlService, request.RequesterSub, request.ProjectId,
            WorkspacePermission.EditContent, cancellationToken);

        var source = await sourceRepository.GetByIdAsync(request.SourceId, cancellationToken);
        if (source is null || source.ProjectId != request.ProjectId)
            throw new RuleException(404, "Source not found.");

        ConnectionConfigRedactor.RequireDistinctKeys(request.ConnectionConfig);
        var connector = connectorFactory.GetConnector(source.ConnectorType);
        // An upload never changes (a new upload is a new source), and responses leave its text out: whatever is sent,
        // its stored settings stay. Otherwise the destination is read by the connector's own parsing, so the check and
        // the request can't disagree.
        var stored = app.OpenSettings(source);
        var config = source.ConnectorType == ConnectorType.StaticDoc
            ? stored
            : ConnectionConfigRedactor.KeepSecrets(
                request.ConnectionConfig,
                stored,
                connector.Destination(request.ConnectionConfig),
                connector.Destination(stored));
        // The same settings in another order or formatting are no change: the stored text stays.
        var changed = !ConnectionConfigRedactor.SameSettings(config, stored);
        SourceConfigValidation.Require(connectorFactory, source.ConnectorType, config);
        // Only changed settings: a rename of a source the account can't read any more still goes through.
        if (changed)
            await connector.ValidateAccessAsync(source.ProjectId, config, cancellationToken);
        // A note that gets longer needs room for the rest. A shorter one always fits, also in a workspace that is full.
        if (source.ConnectorType.KeepsText() && Bytes(config) - Bytes(stored) is > 0 and var more)
            await storage.RequireRoomAsync(access.Workspace, more, cancellationToken);

        if (request.CheckInterval is { } interval && interval != source.CheckInterval)
        {
            CheckIntervalFloor.For(options.Value, access.Workspace.PlanAt(time)).Require(interval);
            source.UpdateCheckInterval(interval, time.GetUtcNow().UtcDateTime);
        }

        source.UpdateName(request.Name);
        if (changed && source.UpdateConnectionConfig(app.SealSettings(source, config))
            && await snapshotRepository.GetLatestSucceededAsync(source.Id, cancellationToken) is { } latest)
        {
            // Validators describe the old settings (another URL, selector or path), so the next check fetches in full.
            latest.ClearValidators();
        }

        await sourceRepository.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Updated source {SourceId}", source.Id);

        return source;
    }

    private static long Bytes(string? text) => Encoding.UTF8.GetByteCount(text ?? string.Empty);
}
