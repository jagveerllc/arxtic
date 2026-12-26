using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Answers;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// Ask your workspace (CONTRACTS C49.4), under <c>/api/workspaces/{slug}</c>: ask a question of the workspace's documents
/// (202 with the run's ID, followed like any assistant request at <c>/assistant/runs/{id}</c> and its stream), and list
/// the person's latest questions.
/// </summary>
public static class AskEndpoints
{
    public static void MapAskEndpoints(this RouteGroupBuilder workspace)
    {
        var ask = workspace.MapGroup("/ask");
        ask.MapPost("", Ask);
        ask.MapGet("/recent", Recent);
    }

    /// <param name="Model">One of the models <c>GET /api/config</c> offers (<c>settings.ai.models</c>, C51); none: the default.</param>
    public sealed record AskRequest(string? Question, Guid? ProjectId, Guid? PreviousRunId, string? Model = null);

    private static async Task<IResult> Ask(
        string slug, [FromBody] AskRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        var runId = await mediator.Send(new AskWorkspaceCommand(principal.RequireSubject(), slug, request.Question ?? "", request.ProjectId, request.PreviousRunId,
            request.Model), ct);
        return Results.Accepted($"/api/workspaces/{slug}/assistant/runs/{runId}", new AssistantEndpoints.AssistantRunStarted(runId));
    }

    private static async Task<IResult> Recent(string slug, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new ListRecentQuestionsQuery(principal.RequireSubject(), slug), ct));
}
