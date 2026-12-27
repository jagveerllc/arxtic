using System.Text;
using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using FluentValidation.Results;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Commands;

/// <summary>
/// Creates a source. A null <paramref name="CheckInterval"/> means Daily, or the floor when that is longer. The new
/// source is due for a check at once. One the project already reads is 409 <c>source-exists</c>
/// (<see cref="SameSource"/>).
/// </summary>
public sealed record CreateSourceCommand(
    Guid ProjectId,
    ConnectorType ConnectorType,
    string Name,
    string? ConnectionConfig,
    string RequesterSub,
    CheckInterval? CheckInterval = null) : IRequest<Source>;

public sealed class CreateSourceCommandValidator : AbstractValidator<CreateSourceCommand>
{
    public CreateSourceCommandValidator()
    {
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.ConnectorType).IsInEnum();
        RuleFor(x => x.CheckInterval).IsInEnum();
        RuleFor(x => x.RequesterSub).NotEmpty();
    }
}

public sealed class CreateSourceCommandHandler(
    ISourceRepository sourceRepository,
    IConnectorFactory connectorFactory,
    IUserRepository userRepository,
    IAccessControlService accessControlService,
    AppSecret app,
    WorkspaceStorage storage,
    TimeProvider clock,
    IOptions<SourcesOptions> options,
    ILogger<CreateSourceCommandHandler> logger) : IRequestHandler<CreateSourceCommand, Source>
{
    public async Task<Source> Handle(CreateSourceCommand request, CancellationToken cancellationToken)
    {
        var (_, access) = await ProjectAccess.RequireMembershipAsync(
            userRepository, accessControlService, request.RequesterSub, request.ProjectId,
            WorkspacePermission.EditContent, cancellationToken);

        SourceConfigValidation.Require(connectorFactory, request.ConnectorType, request.ConnectionConfig);
        if (SameSource.Find(app, await sourceRepository.ListByProjectAsync(request.ProjectId, cancellationToken),
                request.ConnectorType, request.ConnectionConfig) is { } same)
            throw new SourceExistsException(same);
        await connectorFactory.GetConnector(request.ConnectorType)
            .ValidateAccessAsync(request.ProjectId, request.ConnectionConfig, cancellationToken);

        // Without an interval the default is Daily, raised to the floor; an explicit one must meet the floor.
        var floor = CheckIntervalFloor.For(options.Value, access.Workspace.PlanAt(clock));
        var interval = request.CheckInterval ?? floor.Apply(CheckInterval.Daily);
        floor.Require(interval);

        // A note or an uploaded document is kept with its source, so it takes the workspace's storage as a file does.
        if (request.ConnectorType.KeepsText())
            await storage.RequireRoomAsync(access.Workspace, Encoding.UTF8.GetByteCount(request.ConnectionConfig ?? string.Empty), cancellationToken);

        var source = new Source(
            request.ProjectId,
            request.ConnectorType,
            request.Name,
            checkInterval: interval);
        source.UpdateConnectionConfig(app.SealSettings(source, request.ConnectionConfig));

        await sourceRepository.AddAsync(source, cancellationToken);
        await sourceRepository.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Created source {SourceId} ({ConnectorType}) for project {ProjectId}",
            source.Id, source.ConnectorType, source.ProjectId);

        return source;
    }
}

/// <summary>409 <c>source-exists</c>, with the <c>sourceId</c> to use instead.</summary>
public sealed class SourceExistsException : ProblemException
{
    public const string ProblemType = "source-exists";

    public SourceExistsException(Source same)
        : base(ProblemType, 409, "Source exists", $"This project already has this source: \"{same.Name}\".") =>
        Extensions = new Dictionary<string, object?> { ["sourceId"] = same.Id };
}

/// <summary>
/// The source of a project that reads the same thing: the same connector with the same settings. Uploads, text people
/// type and inbound mailboxes hold content of their own, so two of those are never the same.
/// </summary>
public static class SameSource
{
    public static Source? Find(AppSecret app, IEnumerable<Source> sources, ConnectorType type, string? connectionConfig) =>
        type.HoldsItsContent()
            ? null
            : sources.FirstOrDefault(s => s.ConnectorType == type && ConnectionConfigRedactor.SameSettings(app.OpenSettings(s), connectionConfig));
}

/// <summary>
/// Refuses a connector type the server has no connector for, and settings with repeated or case-variant keys or a
/// hidden key in the address (400 <c>invalid-config</c>), then asks the source's connector whether they are usable (a 400 validation error if not).
/// </summary>
public static class SourceConfigValidation
{
    public static void Require(IConnectorFactory connectors, ConnectorType type, string? connectionConfig)
    {
        if (!connectors.Supports(type))
            throw new ValidationException([new ValidationFailure("ConnectorType", $"This server has no {type} connector.")]);
        ConnectionConfigRedactor.RequireDistinctKeys(connectionConfig);
        if (!type.HoldsItsContent())
            ConnectionConfigRedactor.RequireNoneHidden(connectionConfig);
        if (connectors.GetConnector(type).ValidateConfig(connectionConfig) is { } error)
            throw new ValidationException([new ValidationFailure("ConnectionConfig", error)]);
    }
}
