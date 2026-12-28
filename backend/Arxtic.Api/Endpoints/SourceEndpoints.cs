using System.Security.Claims;
using System.Text.Json;
using Arxtic.Api.SignIn;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Queries;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Measurement;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Arxtic.Api.Endpoints;

public static class SourceEndpoints
{
    public static void MapSourceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/sources", CreateSource).MeasureOnSuccess("source_connected")
           .RequireAuthorization();

        app.MapGet("/sources", ListSources)
           .RequireAuthorization();

        app.MapGet("/sources/{sourceId:guid}", GetSource)
           .RequireAuthorization();

        app.MapPut("/sources/{sourceId:guid}", UpdateSource)
           .RequireAuthorization();

        app.MapDelete("/sources/{sourceId:guid}", DeleteSource)
           .RequireAuthorization();

        app.MapPost("/sources/upload", UploadDocumentSource).MeasureOnSuccess("source_connected")
           .RequireAuthorization()
           .LimitSensitive()
           .DisableAntiforgery();
    }

    /// <summary>
    /// <c>GET /api/workspaces/{slug}/sources</c>: every source of the workspace's projects with its project, in one
    /// request (the Sources page).
    /// </summary>
    public static void MapWorkspaceSourceEndpoints(this RouteGroupBuilder workspace) =>
        workspace.MapGet("/sources", ListWorkspaceSources);

    [Authorize]
    private static async Task<IResult> CreateSource(
        Guid projectId,
        [FromBody] CreateSourceRequest request,
        ClaimsPrincipal principal,
        IMediator mediator,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var source = await mediator.Send(
            new CreateSourceCommand(projectId, request.ConnectorType, request.Name, request.ConnectionConfig, principal.RequireSubject(), request.CheckInterval),
            cancellationToken);

        var addresses = await InboundEmailEndpoints.AddressesAsync(http, projectId, [source], cancellationToken);
        return Results.Ok(ToResponse(source, null, addresses.GetValueOrDefault(source.Id)));
    }

    [Authorize]
    private static async Task<IResult> ListSources(
        Guid projectId,
        ClaimsPrincipal principal,
        IMediator mediator,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var sources = await mediator.Send(new ListSourcesByProjectQuery(projectId, principal.RequireSubject()), cancellationToken);
        var hooks = await HookEndpoints.SummariesAsync(http.RequestServices, sources.Select(s => s.Id).ToList(), cancellationToken);
        var addresses = await InboundEmailEndpoints.AddressesAsync(http, projectId, sources, cancellationToken);
        return Results.Ok(sources.Select(s => ToResponse(s, hooks.GetValueOrDefault(s.Id), addresses.GetValueOrDefault(s.Id))));
    }

    [Authorize]
    private static async Task<IResult> ListWorkspaceSources(
        string slug,
        ClaimsPrincipal principal,
        IMediator mediator,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var list = await mediator.Send(new ListWorkspaceSourcesQuery(principal.RequireSubject(), slug), cancellationToken);
        var sources = list.Items.Select(i => i.Source).ToList();
        var hooks = await HookEndpoints.SummariesAsync(http.RequestServices, sources.Select(s => s.Id).ToList(), cancellationToken);
        var addresses = await InboundEmailEndpoints.AddressesAsync(http.RequestServices, list.Role, sources, cancellationToken);
        return Results.Ok(list.Items.Select(i => new WorkspaceSourceResponse(
            ToResponse(i.Source, hooks.GetValueOrDefault(i.Source.Id), addresses.GetValueOrDefault(i.Source.Id)),
            new SourceProjectResponse(i.Project.Id, i.Project.Name, i.Project.ArchivedAt))));
    }

    [Authorize]
    private static async Task<IResult> GetSource(
        Guid projectId,
        Guid sourceId,
        ClaimsPrincipal principal,
        IMediator mediator,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var (source, preview, readBy) = await mediator.Send(new GetSourceByIdQuery(projectId, sourceId, principal.RequireSubject()), cancellationToken);
        return Results.Ok(await ToResponseAsync(http, source, cancellationToken) with { Preview = preview, ReadBy = readBy });
    }

    [Authorize]
    private static async Task<IResult> UpdateSource(
        Guid projectId,
        Guid sourceId,
        [FromBody] UpdateSourceRequest request,
        ClaimsPrincipal principal,
        IMediator mediator,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var source = await mediator.Send(
            new UpdateSourceCommand(projectId, sourceId, request.Name, request.ConnectionConfig, principal.RequireSubject(), request.CheckInterval),
            cancellationToken);

        return Results.Ok(await ToResponseAsync(http, source, cancellationToken));
    }

    [Authorize]
    private static async Task<IResult> DeleteSource(
        Guid projectId,
        Guid sourceId,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken cancellationToken)
    {
        await mediator.Send(new DeleteSourceCommand(projectId, sourceId, principal.RequireSubject()), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// A document source from an uploaded PDF, CSV or text file (multipart: <c>file</c> and <c>name</c>). The body is
    /// read, and parsed, only once the caller may change content in the project (as <see cref="Uploads"/> requires),
    /// so a Viewer's upload costs nothing.
    /// </summary>
    [Authorize]
    private static async Task<IResult> UploadDocumentSource(
        Guid projectId,
        HttpRequest http,
        ClaimsPrincipal principal,
        IMediator mediator,
        IDocumentParser documentParser,
        IUserRepository users,
        IAccessControlService access,
        CancellationToken cancellationToken)
    {
        var sub = principal.RequireSubject();
        await ProjectAccess.RequireAsync(users, access, sub, projectId, cancellationToken, WorkspacePermission.EditContent);
        var upload = await Uploads.ReadAsync(http, IDocumentParser.MaxFileBytes,
            () => new FileTooLargeException(IDocumentParser.MaxFileBytes, "An uploaded document"), cancellationToken);
        var name = upload.Form["name"].ToString();

        if (upload.Content.Length == 0)
            throw new RuleException(400, "The file is empty.");

        if (!documentParser.IsSupported(upload.FileName))
            throw new RuleException(400, "This type of file can't be a source. Upload a PDF, CSV or TXT file.");

        if (string.IsNullOrWhiteSpace(name))
            throw new RuleException(400, "Name is required");

        using var stream = new MemoryStream(upload.Content, writable: false);
        var parseResult = await documentParser.ParseAsync(stream, upload.FileName, upload.ContentType, cancellationToken);

        var connectionConfig = JsonSerializer.Serialize(new
        {
            fileName = upload.FileName,
            fileType = parseResult.FileType,
            originalSizeBytes = parseResult.OriginalSizeBytes,
            uploadedAtUtc = DateTime.UtcNow.ToString("O"),
            parsedContent = parseResult.Text
        });

        // An upload never changes (a new upload is a new source), so it isn't checked on a schedule.
        var source = await mediator.Send(
            new CreateSourceCommand(projectId, ConnectorType.StaticDoc, name.Trim(), connectionConfig, sub, CheckInterval.Manual),
            cancellationToken);

        return Results.Ok(ToResponse(source));
    }

    private static async Task<SourceResponse> ToResponseAsync(HttpContext http, Source source, CancellationToken cancellationToken) =>
        ToResponse(source,
            (await HookEndpoints.SummariesAsync(http.RequestServices, [source.Id], cancellationToken)).GetValueOrDefault(source.Id),
            (await InboundEmailEndpoints.AddressesAsync(http, source.ProjectId, [source], cancellationToken)).GetValueOrDefault(source.Id));

    /// <summary>A new source has no hook (and an upload no address).</summary>
    private static SourceResponse ToResponse(Source source) => ToResponse(source, null, null);

    private static SourceResponse ToResponse(Source source, HookEndpoints.SourceHookSummary? hook, string? inboundAddress)
    {
        var (config, hasToken) = ConnectionConfigRedactor.Redact(source.ConnectionConfig, source.ConnectorType);
        return new SourceResponse(
            source.Id,
            source.ProjectId,
            source.ConnectorType,
            source.Name,
            config,
            hasToken,
            source.HealthStatus,
            source.LastError,
            source.LastFetchedAtUtc,
            source.LastReadAtUtc,
            source.CreatedAtUtc,
            source.UpdatedAtUtc,
            source.CheckInterval,
            source.NextCheckAt,
            source.LastChangedAt,
            hook,
            inboundAddress);
    }

    /// <summary>A null <paramref name="CheckInterval"/> means Daily.</summary>
    public sealed record CreateSourceRequest(
        ConnectorType ConnectorType, string Name, string? ConnectionConfig, CheckInterval? CheckInterval = null);

    /// <summary>
    /// Secret keys left out of <paramref name="ConnectionConfig"/> keep their stored values. A null
    /// <paramref name="CheckInterval"/> keeps the current one.
    /// </summary>
    public sealed record UpdateSourceRequest(string Name, string? ConnectionConfig, CheckInterval? CheckInterval = null);

    /// <summary>One row of <c>GET /api/workspaces/{slug}/sources</c>.</summary>
    public sealed record WorkspaceSourceResponse(SourceResponse Source, SourceProjectResponse Project);

    public sealed record SourceProjectResponse(Guid Id, string Name, DateTime? ArchivedAt);

    public sealed record SourceResponse(
        Guid Id,
        Guid ProjectId,
        ConnectorType ConnectorType,
        string Name,
        string? ConnectionConfig,
        bool HasToken,
        HealthStatus HealthStatus,
        string? LastError,
        DateTime? LastFetchedAtUtc,
        DateTime? LastReadAtUtc,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc,
        CheckInterval CheckInterval,
        DateTime? NextCheckAt,
        DateTime? LastChangedAt,
        HookEndpoints.SourceHookSummary? Hook,
        string? InboundAddress = null)
    {
        /// <summary>How the text last read from it starts; only in the answer for one source.</summary>
        public string? Preview { get; init; }

        /// <summary>The sections that read it; only in the answer for one source.</summary>
        public IReadOnlyList<SourceReaderView>? ReadBy { get; init; }
    }
}
