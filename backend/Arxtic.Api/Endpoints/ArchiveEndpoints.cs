using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Archives;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Project and workspace archives (CONTRACTS C48), under <c>/api/workspaces/{slug}</c>: export a project (anyone who
/// reads it) or the whole workspace (Owners and Admins) as a zip, import a zip into a project (Members and above), and
/// the caller's own archives with their progress and report. The zip itself downloads from a signed link,
/// <c>/api/archives/{id}/download</c>, that needs no sign-in.
/// </summary>
public static class ArchiveEndpoints
{
    public static void MapArchiveEndpoints(this RouteGroupBuilder workspace, RouteGroupBuilder api)
    {
        var archives = workspace.MapGroup("");
        archives.MapPost("/projects/{projectId:guid}/export", ExportProject)
            .Limit("exports", 10);
        archives.MapPost("/export", ExportWorkspace)
            .Limit("exports", 10);
        archives.MapPost("/projects/{projectId:guid}/import", Import).DisableAntiforgery()
            .Limit("imports", 20);
        archives.MapGet("/archives", List);
        archives.MapGet("/archives/{archiveId:guid}", Get);
        archives.MapDelete("/archives/{archiveId:guid}", Delete);

        api.MapGet("/archives/{archiveId:guid}/download", Download).AllowAnonymous();
    }

    private static IResult Created(string slug, ArchiveView archive) =>
        Results.Created($"/api/workspaces/{slug}/archives/{archive.Id}", archive);

    private static async Task<IResult> ExportProject(
        string slug, Guid projectId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Created(slug, await mediator.Send(new ExportProjectArchiveCommand(principal.RequireSubject(), slug, projectId), ct));

    private static async Task<IResult> ExportWorkspace(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Created(slug, await mediator.Send(new ExportWorkspaceArchiveCommand(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> Import(
        string slug, Guid projectId, HttpRequest http, ClaimsPrincipal principal, IMediator mediator,
        IUserRepository users, IAccessControlService access, IOptions<ArchivesOptions> options, CancellationToken ct)
    {
        // Nobody's body is read before they may create content here.
        await WorkspaceAccess.RequireAsync(users, access, principal.RequireSubject(), slug, WorkspacePermission.EditContent, ct);
        var max = options.Value.MaxImportBytes;
        var (fileName, content) = await ArchiveUpload.ReadAsync(http, max, () => new FileTooLargeException(max, "The archive"), ct);
        await using (content)
            return Created(slug, await mediator.Send(new ImportArchiveCommand(principal.RequireSubject(), slug, projectId, fileName, content), ct));
    }

    private static async Task<IResult> List(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListArchivesQuery(principal.RequireSubject(), slug), ct));

    private static async Task<IResult> Get(string slug, Guid archiveId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetArchiveQuery(principal.RequireSubject(), slug, archiveId), ct));

    private static async Task<IResult> Delete(string slug, Guid archiveId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteArchiveCommand(principal.RequireSubject(), slug, archiveId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Download(
        Guid archiveId, [FromQuery] string? exp, [FromQuery] string? sig, HttpContext http, IMediator mediator, ArchiveStore store, CancellationToken ct)
    {
        var archive = await mediator.Send(new DownloadArchiveQuery(archiveId, exp, sig), ct);
        DocumentEndpoints.SafeDownloadHeaders(http.Response);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(archive.FileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.ContentLength = archive.SizeBytes;
        return Results.Stream(body => store.CopyToAsync(archive, body, ct), "application/zip");
    }
}

/// <summary>
/// Reads an archive sent as <c>multipart/form-data</c> (its zip in a part named <c>file</c>) straight to a temporary
/// file, never buffering it in memory and never accepting more than <c>Archives:MaxImportBytes</c> plus the form's
/// overhead. The file is deleted when the returned stream is closed.
/// </summary>
internal static class ArchiveUpload
{
    private const int MaxSections = 8;
    private const int MaxFieldBytes = 4 * 1024;

    public static async Task<(string FileName, FileStream Content)> ReadAsync(
        HttpRequest request, long maxBytes, Func<Exception> tooLarge, CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !string.Equals(type.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new RuleException(400, "Send the archive as multipart/form-data, in a part named 'file'.");
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200)
            throw new RuleException(400, "The form has no boundary.");

        var limit = maxBytes + Uploads.FormOverheadBytes;
        if (request.ContentLength > limit)
            throw tooLarge();
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = limit;

        var reader = new MultipartReader(boundary, request.Body) { HeadersCountLimit = 16, HeadersLengthLimit = 16 * 1024 };
        try
        {
            for (var i = 0; i < MaxSections; i++)
            {
                var section = await reader.ReadNextSectionAsync(cancellationToken);
                if (section is null)
                    break;
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                    throw new RuleException(400, "A part of the form has no Content-Disposition.");
                if (disposition.IsFileDisposition() && HeaderUtilities.RemoveQuotes(disposition.Name).Value == "file")
                {
                    var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value;
                    if (string.IsNullOrEmpty(name))
                        name = HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                    return (name ?? "archive.zip", await CopyAsync(section.Body, maxBytes, tooLarge, cancellationToken));
                }

                // Any other field is small, and skipped.
                var field = new byte[MaxFieldBytes + 1];
                if (await section.Body.ReadAtLeastAsync(field, field.Length, throwOnEndOfStream: false, cancellationToken) > MaxFieldBytes)
                    throw new RuleException(400, "A field of the form is too long.");
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw tooLarge();
        }
        catch (InvalidDataException ex)
        {
            throw new RuleException(400, $"The form couldn't be read: {ex.Message}");
        }
        throw new RuleException(400, "The form has no file part named 'file'.");
    }

    private static async Task<FileStream> CopyAsync(Stream body, long maxBytes, Func<Exception> tooLarge, CancellationToken cancellationToken)
    {
        var file = new FileStream(
            Path.Combine(Path.GetTempPath(), $"arxtic-upload-{Guid.NewGuid():N}.zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw tooLarge();
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await file.FlushAsync(cancellationToken);
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }
}
