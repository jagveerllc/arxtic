using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// What any signed-in person reaches outside a workspace (CONTRACTS C16.3): <c>POST /api/links/{token}/redeem</c>, and
/// <c>/api/shared/**</c>, the documents shared with them. Guests use only these, so no workspace route is ever
/// reachable without membership. Every document route resolves the caller's level with <c>IDocumentAccessResolver</c>,
/// so members can use them too.
/// </summary>
public static class SharedEndpoints
{
    /// <summary>
    /// Maps <c>/links</c> and <c>/shared</c>, and the routes that need no sign-in (<see cref="PublicEndpoints"/>), and
    /// returns the <c>/shared/documents/{documentId}</c> group, where other areas add their routes (comments, C19.5)
    /// through their own extension methods.
    /// </summary>
    public static RouteGroupBuilder MapSharedEndpoints(this RouteGroupBuilder api)
    {
        var links = api.MapGroup("/links").RequireAuthorization();
        links.MapPost("/{token}/redeem", Redeem).Limit("link-redemptions", 30);

        var shared = api.MapGroup("/shared").RequireAuthorization();
        shared.MapGet("", ListShared);
        shared.MapPost("/suggestions/{suggestionId:guid}/reject", RejectSuggestion);

        var document = shared.MapGroup("/documents/{documentId:guid}");
        document.MapGet("", GetShared);
        document.MapDelete("", Leave);
        document.MapPost("/accept-invitation", AcceptInvitation).Limit("link-redemptions", 30);
        document.MapPost("/collab-token", IssueCollabToken)
            .Limit("collab-tokens", 120);
        document.MapGet("/sections", ListSections);
        document.MapGet("/suggestions", ListSuggestions);
        document.MapPost("/person-suggestion", StartPersonSuggestion)
            .Limit("person-suggestions", 10);
        document.MapGet("/export", Export).Limit("exports", 10);
        document.MapGet("/files/{fileId:guid}", GetFile);
        document.MapPost("/files/sign", SignFiles);

        // What needs no sign-in at all: public pages and signed file URLs.
        api.MapPublicEndpoints();
        return document;
    }

    private static async Task<IResult> GetFile(Guid documentId, Guid fileId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        DocumentEndpoints.Download(http, await mediator.Send(new GetSharedFileQuery(principal.RequireSubject(), documentId, fileId), ct), "private, max-age=3600");

    private static async Task<IResult> SignFiles(
        Guid documentId, [FromBody] DocumentEndpoints.SignFilesRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SignSharedFilesCommand(principal.RequireSubject(), documentId, request.FileIds ?? []), ct));

    private static async Task<IResult> Redeem(string token, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new RedeemLinkCommand(principal.RequireSubject(), token), ct));

    private static async Task<IResult> AcceptInvitation(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new AcceptInvitationCommand(principal.RequireSubject(), documentId), ct));

    private static async Task<IResult> ListShared(ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListSharedDocumentsQuery(principal.RequireSubject()), ct));

    private static async Task<IResult> GetShared(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetSharedDocumentQuery(principal.RequireSubject(), documentId), ct));

    private static async Task<IResult> Leave(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new LeaveSharedDocumentCommand(principal.RequireSubject(), documentId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> IssueCollabToken(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new IssueSharedCollabTokenCommand(principal.RequireSubject(), documentId), ct));

    private static async Task<IResult> ListSections(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListSharedSectionsQuery(principal.RequireSubject(), documentId), ct));

    private static async Task<IResult> ListSuggestions(
        Guid documentId, [FromQuery] SuggestionStatus? status, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListSharedSuggestionsQuery(principal.RequireSubject(), documentId, status), ct));

    private static async Task<IResult> StartPersonSuggestion(Guid documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new StartPersonSuggestionCommand(principal.RequireSubject(), null, documentId), ct));

    private static async Task<IResult> RejectSuggestion(
        Guid suggestionId, [FromBody] LiveSectionEndpoints.ResolveRequest? request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(
            new ResolveSuggestionCommand(principal.RequireSubject(), null, suggestionId, Accept: false, request?.Blocks), ct));

    private static async Task<IResult> Export(
        Guid documentId, [FromQuery] string? format, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var exported = await mediator.Send(new ExportSharedDocumentQuery(principal.RequireSubject(), documentId, DocumentEndpoints.ExportFormat(format)), ct);
        DocumentEndpoints.SafeDownloadHeaders(http.Response);
        return Results.File(exported.Content, exported.ContentType, exported.FileName);
    }
}
