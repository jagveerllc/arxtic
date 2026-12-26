using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Agents;
using Arxtic.Application.Collaboration.Comments;
using Arxtic.Domain.Collaboration;
using Jagveer.Platform.Runtime.RateLimits;
using Jagveer.Platform.Runtime.SignIn;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Comments and mentions (CONTRACTS C19.5, C19.8): threads on a document, replies, editing and deleting comments,
/// resolving, reopening and assigning threads, reactions, and the people who can be mentioned. Members use these under
/// <c>/api/workspaces/{slug}</c>; everyone else (guests) the same paths under <c>/api/shared</c>. Every route checks
/// access through <c>IDocumentAccessResolver</c>: Comment level or more, and no access at all is 404.
/// </summary>
public static class CommentEndpoints
{
    /// <summary>The routes under <c>/api/workspaces/{slug}</c>.</summary>
    public static void MapCommentEndpoints(this RouteGroupBuilder workspace)
    {
        // A key is for one workspace, so none of the shared routes takes it.
        var (list, start) = MapDocumentRoutes(workspace.MapGroup("/documents/{documentId:guid}"));
        list.AllowKeys(AgentScopes.Read);
        start.AllowKeys(AgentScopes.Comment);
        MapThreadRoutes(workspace).AllowKeys(AgentScopes.Comment);
    }

    /// <summary>
    /// The same routes under <c>/api/shared</c>, for people the document is shared with: the document's on the sharing
    /// <c>/shared/documents/{documentId}</c> group, the threads' and comments' on a <c>/shared</c> group.
    /// </summary>
    public static void MapSharedCommentEndpoints(this RouteGroupBuilder sharedDocument, IEndpointRouteBuilder api)
    {
        MapDocumentRoutes(sharedDocument);
        MapThreadRoutes(api.MapGroup("/shared").RequireAuthorization());
    }

    private static (RouteHandlerBuilder List, RouteHandlerBuilder Start) MapDocumentRoutes(RouteGroupBuilder document)
    {
        document.MapGet("/mention-candidates", MentionCandidates);
        return (document.MapGet("/comments", ListThreads), document.MapPost("/comments", StartThread).Limit("comments", 30));
    }

    /// <returns>The reply route.</returns>
    private static RouteHandlerBuilder MapThreadRoutes(RouteGroupBuilder group)
    {
        var threads = group.MapGroup("/comment-threads");
        threads.MapPost("/{threadId:guid}/resolve", Resolve);
        threads.MapPost("/{threadId:guid}/reopen", Reopen);
        threads.MapDelete("/{threadId:guid}", DeleteThread);
        threads.MapPut("/{threadId:guid}/assignee", Assign).Limit("comments", 30);

        var comments = group.MapGroup("/comments");
        comments.MapPut("/{commentId:guid}", Edit);
        comments.MapDelete("/{commentId:guid}", Delete);
        comments.MapPut("/{commentId:guid}/reactions/{reaction}", React).Limit("comment-reactions", 60);
        comments.MapDelete("/{commentId:guid}/reactions/{reaction}", Unreact).Limit("comment-reactions", 60);
        return threads.MapPost("/{threadId:guid}/replies", Reply).Limit("comments", 30);
    }

    /// <summary>The route's workspace slug, or null under <c>/api/shared</c>.</summary>
    private static string? Slug(HttpContext http) => http.Request.RouteValues["slug"]?.ToString();

    private static async Task<IResult> ListThreads(
        Guid documentId, [FromQuery] CommentThreadFilter? status, [FromQuery] string? cursor, [FromQuery] int? limit, HttpContext http,
        ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(
            new ListCommentThreadsQuery(principal.RequireSubject(), Slug(http), documentId, status ?? CommentThreadFilter.All, cursor, limit), ct));

    private static async Task<IResult> StartThread(
        Guid documentId, [FromBody] StartThreadRequest request, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var anchor = request.Anchor is { } a
            ? new CommentAnchorRequest(new TextPointRequest(a.Start?.Block ?? "", a.Start?.Offset ?? -1),
                new TextPointRequest(a.End?.Block ?? "", a.End?.Offset ?? -1), a.Quote ?? "")
            : null;
        var thread = await mediator.Send(new CreateCommentThreadCommand(principal.RequireSubject(), Slug(http), documentId, anchor, request.SuggestionId, request.Body, ViaAgent(principal)), ct);
        // There is no route for one thread: the thread is the body.
        return Results.Created((string?)null, thread);
    }

    private static async Task<IResult> MentionCandidates(
        Guid documentId, [FromQuery] string? q, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListMentionCandidatesQuery(principal.RequireSubject(), Slug(http), documentId, q), ct));

    private static async Task<IResult> Reply(
        Guid threadId, [FromBody] CommentBodyRequest request, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var comment = await mediator.Send(new ReplyToThreadCommand(principal.RequireSubject(), Slug(http), threadId, request.Body, ViaAgent(principal)), ct);
        return Results.Created((string?)null, comment);
    }

    private static async Task<IResult> Resolve(Guid threadId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetThreadStatusCommand(principal.RequireSubject(), Slug(http), threadId, CommentThreadStatus.Resolved), ct));

    private static async Task<IResult> Reopen(Guid threadId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetThreadStatusCommand(principal.RequireSubject(), Slug(http), threadId, CommentThreadStatus.Open), ct));

    private static async Task<IResult> DeleteThread(Guid threadId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteThreadCommand(principal.RequireSubject(), Slug(http), threadId), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Edit(
        Guid commentId, [FromBody] CommentBodyRequest request, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new EditCommentCommand(principal.RequireSubject(), Slug(http), commentId, request.Body), ct));

    private static async Task<IResult> Delete(Guid commentId, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new DeleteCommentCommand(principal.RequireSubject(), Slug(http), commentId), ct);
        return Results.NoContent();
    }

    /// <summary>What wrote for the person, or null when they did it themselves.</summary>
    private static string? ViaAgent(ClaimsPrincipal principal) => principal.AgentName() is { } name ? AgentNames.AgentName(name) : null;

    private static async Task<IResult> Assign(
        Guid threadId, [FromBody] AssignRequest request, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new AssignThreadCommand(principal.RequireSubject(), Slug(http), threadId, request.UserId), ct));

    private static async Task<IResult> React(
        Guid commentId, string reaction, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetCommentReactionCommand(principal.RequireSubject(), Slug(http), commentId, reaction, On: true), ct));

    private static async Task<IResult> Unreact(
        Guid commentId, string reaction, HttpContext http, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new SetCommentReactionCommand(principal.RequireSubject(), Slug(http), commentId, reaction, On: false), ct));

    /// <summary><c>userId: null</c> takes the assignment off.</summary>
    public sealed record AssignRequest(Guid? UserId);

    /// <summary>A point in a block: its id, and the inline units before the point (C19.2 <c>TextPoint</c>).</summary>
    public sealed record TextPointDto(string? Block, int? Offset);

    /// <summary>The range commented on, from the editor's own copy of the document, and its text.</summary>
    public sealed record AnchorDto(TextPointDto? Start, TextPointDto? End, string? Quote);

    /// <summary><c>anchor: null</c> starts a document-level thread; <c>suggestionId</c> ties it to a suggestion.</summary>
    public sealed record StartThreadRequest(AnchorDto? Anchor, Guid? SuggestionId, string? Body);

    public sealed record CommentBodyRequest(string? Body);
}
