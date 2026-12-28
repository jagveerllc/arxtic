using System.Security.Claims;
using System.Threading.RateLimiting;
using Arxtic.Api.SignIn;
using Arxtic.Application.Agents;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Personal;
using Arxtic.Application.Documents.Queries;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Documents.Versions;
using Arxtic.Application.Google;
using Arxtic.Application.Tools;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Measurement;
using Jagveer.Platform.Runtime.RateLimits;
using Jagveer.Platform.Runtime.SignIn;
using Jagveer.Platform.Runtime.Storage;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Documents, under <c>/api/workspaces/{slug}</c> (CONTRACTS C12): list, create, read, change, trash, restore,
/// delete, duplicate, the collab token the editor connects with, versions, import and export, files and search, the
/// caller's starred and recent documents (C12.1), and sharing (<see cref="SharingEndpoints"/>). Viewers read (and star);
/// Members and above change.
/// </summary>
public static class DocumentEndpoints
{
    public static void MapDocumentEndpoints(this RouteGroupBuilder workspace)
    {
        var documents = workspace.MapGroup("/documents");
        documents.MapGet("", ListDocuments).AllowKeys(AgentScopes.Read);
        documents.MapPost("", CreateDocument).MeasureOnSuccess("document_created").AllowKeys(AgentScopes.Apply);
        // The caller's own lists (C12.1).
        documents.MapGet("/starred", ListStarredDocuments);
        documents.MapGet("/recent", ListRecentDocuments);
        documents.MapPut("/{documentId:guid}/star", StarDocument);
        documents.MapDelete("/{documentId:guid}/star", UnstarDocument);
        documents.MapPost("/{documentId:guid}/visits", RecordDocumentVisit);
        documents.MapPost("/{documentId:guid}/duplicate", DuplicateDocument)
            .Limit("duplicates", 10);
        documents.MapGet("/{documentId:guid}", GetDocument).AllowKeys(AgentScopes.Read);
        documents.MapPut("/{documentId:guid}", UpdateDocument);
        documents.MapDelete("/{documentId:guid}", DeleteDocument);
        documents.MapPost("/{documentId:guid}/restore-from-trash", RestoreDocument);
        documents.MapPost("/{documentId:guid}/collab-token", IssueCollabToken)
            .Limit("collab-tokens", 120);
        documents.MapPost("/import", ImportDocument).DisableAntiforgery()
            .Limit("imports", 20);
        // Google Docs, through the same import (CONTRACTS C36.5).
        documents.MapPost("/import-google", ImportGoogleDoc)
            .Limit("imports", 20);
        documents.MapGet("/{documentId:guid}/export", ExportDocument).AllowKeys(AgentScopes.Read)
            .Limit("exports", 10);

        documents.MapGet("/{documentId:guid}/versions", ListVersions);
        documents.MapPost("/{documentId:guid}/versions", NameVersion);
        documents.MapGet("/{documentId:guid}/versions/{versionId:guid}", GetVersion);
        documents.MapPost("/{documentId:guid}/versions/{versionId:guid}/restore", RestoreVersion);

        var files = workspace.MapGroup("/files");
        files.MapPost("", UploadFile).DisableAntiforgery()
            .Limit("uploads", 60);
        files.MapGet("/usage", GetFilesUsage);
        files.MapGet("/{fileId:guid}", GetFile);
        files.MapPost("/sign", SignFiles);

        workspace.MapGet("/search", Search).AllowKeys(AgentScopes.Read)
            .Limit("search", SearchLimit);

        workspace.MapSharingEndpoints();
    }

    /// <summary>
    /// Served files and exports never run in the API's origin: no sniffing, no scripts or plugins, no embedding as a
    /// document of their own.
    /// </summary>
    private const string DownloadContentSecurityPolicy = "default-src 'none'; sandbox";

    private static async Task<IResult> ListDocuments(
        string slug,
        [FromQuery] Guid? projectId,
        [FromQuery] string? q,
        [FromQuery] bool? deleted,
        [FromQuery] int? limit,
        ClaimsPrincipal principal,
        IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListDocumentsQuery(principal.RequireSubject(), slug, projectId, q, deleted ?? false, limit), ct));

    private static async Task<IResult> CreateDocument(
        string slug, [FromBody] CreateDocumentRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        // A template can add sources and scheduled updates.
        if (principal.IsKey() && request.Content?.TemplateKey is not null)
            throw new RuleException(403, "API keys can create blank or Markdown documents only.");
        var content = request.Content is null
            ? null
            : new CreateDocumentContent(request.Content.Markdown, request.Content.TemplateKey, request.Content.Inputs, request.Content.Timezone);
        var document = await mediator.Send(
            new CreateDocumentCommand(principal.RequireSubject(), slug, request.ProjectId, request.Title ?? string.Empty, content), ct);
        return Results.Created($"/api/workspaces/{slug}/documents/{document.Id}", document);
    }

    private static async Task<IResult> ListStarredDocuments(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListStarredDocumentsQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> ListRecentDocuments(
        string slug, [FromQuery] int? limit, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListRecentDocumentsQuery(principal.RequireSubject(), slug, limit), ct));

    private static async Task<IResult> StarDocument(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new StarDocumentCommand(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> UnstarDocument(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new UnstarDocumentCommand(principal.RequireSubject(), slug, documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RecordDocumentVisit(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new RecordDocumentVisitCommand(principal.RequireSubject(), slug, documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DuplicateDocument(
        string slug, Guid documentId, [FromBody] DuplicateDocumentRequest? request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var document = await mediator.Send(
            new DuplicateDocumentCommand(principal.RequireSubject(), slug, documentId, request?.ProjectId, request?.Title), ct);
        return Results.Created($"/api/workspaces/{slug}/documents/{document.Id}", document);
    }

    private static async Task<IResult> GetDocument(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetDocumentQuery(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> UpdateDocument(
        string slug, Guid documentId, [FromBody] UpdateDocumentRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(
            new UpdateDocumentCommand(
                principal.RequireSubject(), slug, documentId, request.Title, request.Brief, request.ProjectId, request.PreviousTitle, request.PreviousBrief), ct));

    private static async Task<IResult> DeleteDocument(
        string slug, Guid documentId, [FromQuery] bool? permanent, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteDocumentCommand(principal.RequireSubject(), slug, documentId, permanent ?? false), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RestoreDocument(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new RestoreDocumentCommand(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> IssueCollabToken(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new IssueCollabTokenCommand(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> ImportDocument(
        string slug, HttpRequest http, ClaimsPrincipal principal, IMediator mediator,
        IUserRepository users, IAccessControlService access, IOptions<DocumentsOptions> documentsOptions, CancellationToken ct)
    {
        // A Viewer's (or anyone's) body is only read once they may create content here.
        await WorkspaceAccess.RequireAsync(users, access, principal.RequireSubject(), slug, WorkspacePermission.EditContent, ct);
        // Up to the larger cap (a Word file's); the command applies each format's own.
        var max = Math.Max(ImportDocumentCommand.MaxBytes, documentsOptions.Value.MaxDocxImportBytes);
        var upload = await Uploads.ReadAsync(http, max, () => new FileTooLargeException(max, "An imported file"), ct);
        if (!Guid.TryParse(upload.Form["projectId"], out var projectId))
            throw new RuleException(400, "The form needs a projectId field.");

        var document = await mediator.Send(
            new ImportDocumentCommand(principal.RequireSubject(), slug, projectId, upload.FileName, upload.ContentType, upload.Content), ct);
        return Results.Created($"/api/workspaces/{slug}/documents/{document.Id}", document);
    }

    private static async Task<IResult> ImportGoogleDoc(
        string slug, [FromBody] ImportGoogleDocRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var document = await mediator.Send(
            new ImportGoogleDocCommand(principal.RequireSubject(), slug, request.ProjectId, request.File ?? string.Empty), ct);
        return Results.Created($"/api/workspaces/{slug}/documents/{document.Id}", document);
    }

    private static async Task<IResult> ExportDocument(
        string slug, Guid documentId, [FromQuery] string? format, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var output = ExportFormat(format);
        // Other formats may include attachments or signed URLs outside the document text grant.
        if (principal.IsKey() && output != CollabFormat.Markdown)
            throw new RuleException(403, "API keys can export Markdown only.");
        var exported = await mediator.Send(new ExportDocumentQuery(principal.RequireSubject(), slug, documentId, output), ct);
        SafeDownloadHeaders(http.Response);
        return Results.File(exported.Content, exported.ContentType, exported.FileName);
    }

    private static async Task<IResult> ListVersions(
        string slug, Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListVersionsQuery(principal.RequireSubject(), slug, documentId), ct));

    private static async Task<IResult> NameVersion(
        string slug, Guid documentId, [FromBody] NameVersionRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var version = await mediator.Send(new NameVersionCommand(principal.RequireSubject(), slug, documentId, request.Name ?? string.Empty), ct);
        return Results.Created($"/api/workspaces/{slug}/documents/{documentId}/versions/{version.Id}", version);
    }

    private static async Task<IResult> GetVersion(
        string slug, Guid documentId, Guid versionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetVersionQuery(principal.RequireSubject(), slug, documentId, versionId), ct));

    private static async Task<IResult> RestoreVersion(
        string slug, Guid documentId, Guid versionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new RestoreVersionCommand(principal.RequireSubject(), slug, documentId, versionId), ct));

    private static async Task<IResult> UploadFile(
        string slug, HttpRequest http, IOptions<StorageOptions> storage, ClaimsPrincipal principal, IMediator mediator,
        IUserRepository users, IAccessControlService access, CancellationToken ct)
    {
        await WorkspaceAccess.RequireAsync(users, access, principal.RequireSubject(), slug, WorkspacePermission.EditContent, ct);
        var max = storage.Value.MaxFileBytes;
        var upload = await Uploads.ReadAsync(http, max, () => new FileTooLargeException(max), ct);
        Guid? documentId = null;
        if (upload.Form.TryGetValue("documentId", out var raw) && !string.IsNullOrWhiteSpace(raw))
            documentId = Guid.TryParse(raw, out var parsed) ? parsed : throw new RuleException(400, "documentId must be a UUID.");

        var file = await mediator.Send(
            new UploadFileCommand(principal.RequireSubject(), slug, documentId, upload.FileName, upload.ContentType, upload.Content), ct);
        return Results.Created(file.Url, file);
    }

    private static async Task<IResult> GetFilesUsage(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetFilesUsageQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> GetFile(
        string slug, Guid fileId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var file = await mediator.Send(new GetFileQuery(principal.RequireSubject(), slug, fileId), ct);
        // Files never change, and only members of their workspace reach them: the browser may keep them a while.
        return Download(http, file, "private, max-age=3600");
    }

    private static async Task<IResult> SignFiles(
        string slug, [FromBody] SignFilesRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SignFilesCommand(principal.RequireSubject(), slug, request.FileIds ?? []), ct));

    /// <summary>
    /// A stored file with the download headers (C12): <c>nosniff</c> and a sandbox CSP; images inline, anything else an
    /// attachment; text with its charset.
    /// </summary>
    internal static IResult Download(HttpContext http, FileDownload file, string cacheControl)
    {
        SafeDownloadHeaders(http.Response);
        http.Response.Headers.CacheControl = cacheControl;
        // Images show in documents; anything else is only ever downloaded.
        var disposition = new ContentDispositionHeaderValue(file.Inline ? "inline" : "attachment");
        disposition.SetHttpFileName(file.FileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        var contentType = file.ContentType.StartsWith("text/", StringComparison.Ordinal) ? file.ContentType + "; charset=utf-8" : file.ContentType;
        http.Response.ContentLength = file.Size;
        return Results.Stream(file.Content, contentType);
    }

    private static RateLimitPartition<string> SearchLimit(HttpContext context)
    {
        var related = context.Request.Query["related"].Any(value => bool.TryParse(value, out var enabled) && enabled);
        var person = context.User.FindFirstValue("sub") ?? context.User.AgentId() ?? RateLimitSetup.AddressOf(context);
        return RateLimitPartition.GetFixedWindowLimiter($"{related}:{person}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = related ? 12 : 90,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    }

    private static async Task<IResult> Search(
        string slug, [FromQuery] string? q, [FromQuery] bool? related, [AsParameters] SearchFilters filters, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SearchDocumentsQuery(principal.RequireSubject(), slug, q ?? string.Empty, filters, related is true), ct));

    /// <summary>
    /// The <c>format</c> query of an export: <c>md</c> (the default; <c>markdown</c> too), <c>html</c> or <c>docx</c>.
    /// </summary>
    internal static CollabFormat ExportFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "md" or "markdown" or null or "" => CollabFormat.Markdown,
        "html" => CollabFormat.Html,
        "docx" => CollabFormat.Docx,
        _ => throw new RuleException(400, "format must be md (or markdown), html or docx.")
    };

    internal static void SafeDownloadHeaders(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = DownloadContentSecurityPolicy;
    }

    public sealed record NameVersionRequest(string? Name);

    /// <summary><c>file</c>: a Google Docs link or a Drive file ID.</summary>
    public sealed record ImportGoogleDocRequest(Guid ProjectId, string? File);

    /// <summary>At most 200 file ids (C22).</summary>
    public sealed record SignFilesRequest(IReadOnlyList<Guid>? FileIds);

    /// <summary><c>content</c> is <c>{markdown}</c> or <c>{templateKey, inputs}</c>; omitted, the document starts empty.</summary>
    public sealed record CreateDocumentRequest(Guid ProjectId, string? Title, CreateDocumentContentRequest? Content);

    /// <summary><c>timezone</c> (IANA, UTC when omitted) is where a template's daily and weekly rhythms keep time.</summary>
    public sealed record CreateDocumentContentRequest(string? Markdown, string? TemplateKey, System.Text.Json.JsonElement? Inputs, string? Timezone);

    /// <summary>
    /// Omitted fields stay as they are; an empty <c>brief</c> clears it. <c>previousTitle</c> and <c>previousBrief</c>:
    /// what the change started from (409 when it is something else by now).
    /// </summary>
    public sealed record UpdateDocumentRequest(string? Title, string? Brief, Guid? ProjectId, string? PreviousTitle, string? PreviousBrief);

    /// <summary>Where the copy goes (the original's project when omitted) and its title ("Copy of …" when omitted).</summary>
    public sealed record DuplicateDocumentRequest(Guid? ProjectId, string? Title);
}
