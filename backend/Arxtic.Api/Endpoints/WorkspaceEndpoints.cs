using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Application.Workspaces.Queries;
using MediatR;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// The caller's workspaces, one with its members, and its activity log. Accounts manages workspaces, members and plans.
/// docs/workspaces.md lists the routes.
/// </summary>
public static class WorkspaceEndpoints
{
    /// <summary>Maps <c>/workspaces</c> and returns the <c>/workspaces/{slug}</c> group for content routes.</summary>
    public static RouteGroupBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var workspaces = app.MapGroup("/workspaces").RequireAuthorization();
        workspaces.MapGet("", ListWorkspaces);

        var workspace = workspaces.MapGroup($"/{{{RequireWorkspaceFilter.SlugRouteValue}}}")
            .AddEndpointFilter<RequireWorkspaceFilter>();
        workspace.MapGet("", GetWorkspace);
        workspace.MapGet("/activity", GetActivity);

        return workspace;
    }

    private static async Task<IResult> ListWorkspaces(ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListMyWorkspacesQuery(principal.RequireSubject()), ct));

    private static async Task<IResult> GetWorkspace(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetWorkspaceDetailQuery(principal.RequireSubject(), slug), ct));

    /// <summary>The activity log (C50.3), newest first, for Owners and Admins.</summary>
    private static async Task<IResult> GetActivity(
        string slug, string? category, string? cursor, int? limit, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetWorkspaceActivityQuery(principal.RequireSubject(), slug, category, cursor, limit), ct));
}
