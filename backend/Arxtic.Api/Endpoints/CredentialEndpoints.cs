using System.Security.Claims;
using System.Text.Json;
using Arxtic.Api.SignIn;
using Arxtic.Application.Sources.Credentials;
using Jagveer.Platform.Runtime.RateLimits;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// A project's connected accounts (CONTRACTS C33.4), under <c>/api/workspaces/{slug}/projects/{projectId}</c>. No answer
/// ever holds a token.
/// <list type="bullet">
/// <item><c>GET credentials</c>: any member.</item>
/// <item><c>PUT credentials/{provider} {token, metadata?}</c>: Edit; a pasted token, checked with the provider first.
/// 201 when new.</item>
/// <item><c>DELETE credentials/{id}</c>: the person who connected it, an Owner or an Admin; revokes at the
/// provider where it can. 204.</item>
/// </list>
/// OAuth connections start at <c>GET /api/connectors/{provider}/authorize</c> (<see cref="ConnectorEndpoints"/>).
/// </summary>
public static class CredentialEndpoints
{
    public static void MapCredentialEndpoints(this IEndpointRouteBuilder project)
    {
        project.MapGet("/credentials", List)
               .RequireAuthorization();

        project.MapPut("/credentials/{provider}", Put)
               .RequireAuthorization()
               .LimitSensitive();

        project.MapDelete("/credentials/{accountId:guid}", Disconnect)
               .RequireAuthorization();
    }

    private static async Task<IResult> List(Guid projectId, ClaimsPrincipal principal, IMediator mediator, CancellationToken cancellationToken) =>
        Results.Ok(await mediator.Send(new ListProjectCredentialsQuery(projectId, principal.RequireSubject()), cancellationToken));

    private static async Task<IResult> Put(
        Guid projectId, string provider, [FromBody] PutCredentialRequest request, HttpContext httpContext, ClaimsPrincipal principal,
        IMediator mediator, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new PutTokenCredentialCommand(projectId, provider, request.Token ?? string.Empty, request.Metadata, principal.RequireSubject()),
            cancellationToken);
        return result.Created ? Results.Created(httpContext.Request.Path.Value, result.Credential) : Results.Ok(result.Credential);
    }

    private static async Task<IResult> Disconnect(
        Guid projectId, Guid accountId, ClaimsPrincipal principal, IMediator mediator, CancellationToken cancellationToken)
    {
        await mediator.Send(new DisconnectCredentialCommand(projectId, accountId, principal.RequireSubject()), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>A pasted token, and settings that aren't secret (Jira: <c>{site, flavor, email}</c>).</summary>
    public sealed record PutCredentialRequest(string? Token, JsonElement? Metadata);
}
