using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.LiveSections.Notifications;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// The routes that the shared notifications page reads (CONTRACTS C23.2): anyone's inbox across their workspaces and the
/// documents shared with them (signed in; no <c>workspaces</c> claim is needed).
/// </summary>
public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder api)
    {
        var notifications = api.MapGroup("/notifications").RequireAuthorization();
        notifications.MapGet("", List);
        notifications.MapGet("/count", Count);
        notifications.MapPost("/seen", See);
        notifications.MapPost("/read", MarkRead);
    }

    /// <param name="kind">Kinds, separated by commas. Without it: every kind.</param>
    private static async Task<IResult> List(
        [FromQuery] string? cursor, [FromQuery] int? limit, [FromQuery] bool? unread, [FromQuery] string? kind, ClaimsPrincipal principal,
        IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListNotificationsQuery(principal.RequireSubject(), cursor, limit, unread ?? false,
            string.IsNullOrWhiteSpace(kind) ? null : kind.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), ct));

    private static async Task<IResult> Count(ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(new { Count = await mediator.Send(new CountNewNotificationsQuery(principal.RequireSubject()), ct) });

    private static async Task<IResult> See(ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new SeeNotificationsCommand(principal.RequireSubject()), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> MarkRead(
        [FromBody] MarkReadRequest? request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new MarkNotificationsReadCommand(principal.RequireSubject(), request?.Ids), ct);
        return Results.NoContent();
    }

    /// <summary>Without <c>ids</c>: all of them.</summary>
    public sealed record MarkReadRequest(IReadOnlyList<Guid>? Ids);
}
