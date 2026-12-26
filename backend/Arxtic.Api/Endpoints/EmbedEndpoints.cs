using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Documents.Embeds;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Transclusion (CONTRACTS C42.6): an embedded section for members (<c>/api/workspaces/{slug}/documents/{docId}/embeds/{sectionId}</c>)
/// and through the shared routes (<c>/api/shared/documents/{docId}/embeds/{sectionId}</c>), each with an ETag and a 304;
/// the picker's sections (<c>sections?q=&amp;exclude=</c>) and where a section is shown (<c>sections/{id}/embedded-in</c>).
/// Live values (C42.8): what one says and where it comes from, and keeping it current in a document. They share one limit
/// per user. Inserting an embed needs no route: an editor adds the node in the editor, and every read checks access.
/// </summary>
public static class EmbedEndpoints
{
    public static void MapEmbedEndpoints(this RouteGroupBuilder workspace, RouteGroupBuilder sharedDocument)
    {
        workspace.MapGet("/documents/{documentId:guid}/embeds/{sectionId:guid}", GetEmbed)
            .Limit("embeds", 120);
        workspace.MapGet("/documents/{documentId:guid}/values/{sectionId:guid}", GetValue)
            .Limit("embeds", 120);
        workspace.MapPut("/documents/{documentId:guid}/values/{sectionId:guid}", KeepValue)
            .Limit("embeds", 120);
        workspace.MapGet("/sections", ListEmbeddable)
            .Limit("embeds", 120);
        workspace.MapGet("/sections/{sectionId:guid}/embedded-in", EmbeddedIn)
            .Limit("embeds", 120);
        sharedDocument.MapGet("/embeds/{sectionId:guid}", GetSharedEmbed)
            .Limit("embeds", 120);
    }

    private static async Task<IResult> GetEmbed(
        string slug, Guid documentId, Guid sectionId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Answer(http, await mediator.Send(
            new GetSectionEmbedQuery(principal.RequireSubject(), slug, documentId, sectionId, http.Request.Headers.IfNoneMatch.ToString()), ct));

    private static async Task<IResult> GetSharedEmbed(
        Guid documentId, Guid sectionId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Answer(http, await mediator.Send(
            new GetSharedSectionEmbedQuery(principal.RequireSubject(), documentId, sectionId, http.Request.Headers.IfNoneMatch.ToString()), ct));

    private static async Task<IResult> GetValue(
        string slug, Guid documentId, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetLiveValueQuery(principal.RequireSubject(), slug, documentId, sectionId), ct));

    private static async Task<IResult> KeepValue(
        string slug, Guid documentId, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new KeepLiveValueCommand(principal.RequireSubject(), slug, documentId, sectionId), ct));

    private static async Task<IResult> ListEmbeddable(
        string slug, [FromQuery] string? q, [FromQuery] Guid? exclude, [FromQuery] Guid? valuesFor, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListEmbeddableSectionsQuery(principal.RequireSubject(), slug, q, exclude, valuesFor), ct));

    private static async Task<IResult> EmbeddedIn(string slug, Guid sectionId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListEmbeddedInQuery(principal.RequireSubject(), slug, sectionId), ct));

    /// <summary>The view, or 304 for a copy that is still current; never cached past a revalidation, and per person.</summary>
    private static IResult Answer(HttpContext http, SectionEmbedResult result)
    {
        http.Response.Headers.ETag = result.ETag;
        http.Response.Headers.CacheControl = "private, no-cache";
        return result.View is null ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(result.View);
    }
}
