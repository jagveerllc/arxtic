using System.Runtime.CompilerServices;
using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Assistant;
using Arxtic.Domain.Assistant;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Arxtic.Api.Endpoints;

/// <summary>
/// The assistant (CONTRACTS C28.5), under <c>/api/workspaces/{slug}</c>: start a request on a document or a draft in a
/// project (202 with the run's ID), read a run, follow it as server-sent events, and cancel it. A run is only its
/// requester's: anyone else gets 404.
/// </summary>
public static class AssistantEndpoints
{
    /// <summary>How often the stream reads the run (a run may be running in another API process).</summary>
    public static TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(300);

    public static void MapAssistantEndpoints(this RouteGroupBuilder workspace)
    {
        workspace.MapPost("/documents/{documentId:guid}/assistant", StartOnDocument);
        var assistant = workspace.MapGroup("/assistant");
        assistant.MapPost("", StartDraft);
        assistant.MapGet("/running", GetRunning);
        assistant.MapGet("/runs/{runId:guid}", GetRun);
        assistant.MapGet("/runs/{runId:guid}/stream", StreamRun).LimitStreams();
        assistant.MapPost("/runs/{runId:guid}/cancel", CancelRun);
    }

    public sealed record AssistantSelectionRequest(IReadOnlyList<string>? Blocks);

    /// <param name="Model">One of the models <c>GET /api/config</c> offers (<c>settings.ai.models</c>, C51); none: the default.</param>
    public sealed record StartAssistantRequest(
        AssistantMode? Mode, string? Prompt, AssistantSelectionRequest? Selection, IReadOnlyList<Guid>? SourceIds, Guid? PreviousRunId,
        string? Model = null);

    /// <param name="Model">One of the models <c>GET /api/config</c> offers (<c>settings.ai.models</c>, C51); none: the default.</param>
    public sealed record StartDraftRequest(AssistantMode? Mode, string? Prompt, Guid? ProjectId, IReadOnlyList<Guid>? SourceIds, string? Model = null);

    public sealed record AssistantRunStarted(Guid RunId);

    private static async Task<IResult> StartOnDocument(
        string slug, Guid documentId, [FromBody] StartAssistantRequest request, ClaimsPrincipal principal, IMediator mediator,
        CancellationToken ct)
    {
        var mode = request.Mode ?? AssistantMode.Ask;
        if (mode == AssistantMode.Draft)
            throw new RuleException(400, "A draft starts from a project: POST /assistant.");
        if (mode == AssistantMode.Workspace)
            throw new RuleException(400, "A question to the whole workspace is asked with POST /ask.");
        return await StartAsync(mediator, new StartAssistantRunCommand(principal.RequireSubject(), slug, mode, request.Prompt ?? "", documentId, null,
            request.Selection?.Blocks, request.SourceIds, request.PreviousRunId, request.Model), ct);
    }

    private static async Task<IResult> StartDraft(
        string slug, [FromBody] StartDraftRequest request, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        if (request.Mode is { } mode && mode != AssistantMode.Draft)
            throw new RuleException(400, "Only a draft starts from a project; the other modes work on a document.");
        return await StartAsync(mediator, new StartAssistantRunCommand(principal.RequireSubject(), slug, AssistantMode.Draft, request.Prompt ?? "", null,
            request.ProjectId, null, request.SourceIds, null, request.Model), ct);
    }

    private static async Task<IResult> StartAsync(IMediator mediator, StartAssistantRunCommand command, CancellationToken ct)
    {
        var runId = await mediator.Send(command, ct);
        return Results.Accepted($"/api/workspaces/{command.WorkspaceSlug}/assistant/runs/{runId}", new AssistantRunStarted(runId));
    }

    private static async Task<IResult> GetRunning(string slug, Guid? documentId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        await mediator.Send(new GetRunningAssistantRunQuery(principal.RequireSubject(), slug, documentId), ct) is { } run
            ? Results.Ok(run)
            : Results.NoContent();

    private static async Task<IResult> GetRun(string slug, Guid runId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct) =>
        Results.Ok(await mediator.Send(new GetAssistantRunQuery(principal.RequireSubject(), slug, runId), ct));

    private static async Task<IResult> CancelRun(string slug, Guid runId, ClaimsPrincipal principal, IMediator mediator, CancellationToken ct)
    {
        await mediator.Send(new CancelAssistantRunCommand(principal.RequireSubject(), slug, runId), ct);
        return Results.NoContent();
    }

    /// <summary>The run from its start until it ends (C28.5). Counts toward what one person can follow at once (C11).</summary>
    private static async Task<IResult> StreamRun(
        string slug, Guid runId, ClaimsPrincipal principal, IMediator mediator, IAssistantRunRepository runs, CancellationToken ct)
    {
        // 404 for someone else's run.
        await mediator.Send(new GetAssistantRunQuery(principal.RequireSubject(), slug, runId), ct);
        return new EventStream(EventsAsync(runId, runs, ct));
    }

    /// <summary>
    /// <c>step {tool, label}</c> for each tool step, <c>document {documentId}</c> once a draft's document exists, then
    /// <c>answer {markdown, citations}</c>, <c>suggestion {suggestionId, edits}</c> and <c>sections {proposals}</c> as it
    /// produced them, or <c>failed {message}</c>, and last <c>done {status}</c>.
    /// </summary>
    private static async IAsyncEnumerable<StreamEvent> EventsAsync(
        Guid runId, IAssistantRunRepository runs, [EnumeratorCancellation] CancellationToken ct)
    {
        var steps = 0;
        var document = false;
        while (true)
        {
            var run = await runs.ReadAsync(runId, ct) ?? throw new RuleException(404, "The request isn't available any more.");
            for (; steps < run.StepLog.Count; steps++)
                yield return new StreamEvent("step", new { tool = run.StepLog[steps].Tool, label = run.StepLog[steps].Label });
            if (!document && run.CreatedDocumentId is { } documentId)
            {
                document = true;
                yield return new StreamEvent("document", new { documentId });
            }
            if (run.IsFinished)
            {
                foreach (var ended in Ending(run))
                    yield return ended;
                yield break;
            }
            await Task.Delay(PollInterval, ct);
        }
    }

    private static IEnumerable<StreamEvent> Ending(AssistantRun run)
    {
        var view = AssistantRunView.From(run);
        if (run.Status == AssistantRunStatus.Succeeded)
        {
            if (view.Answer is { } answer)
                yield return new StreamEvent("answer", new { markdown = answer, citations = view.Citations, allowedLinks = view.AllowedLinks });
            if (view.SuggestionId is not null || view.Edits is not null)
                yield return new StreamEvent("suggestion", new { suggestionId = view.SuggestionId, edits = view.Edits });
            if (view.Proposals.Count > 0)
                yield return new StreamEvent("sections", new { proposals = view.Proposals });
        }
        else if (run.Status == AssistantRunStatus.Failed)
        {
            yield return new StreamEvent("failed", new { message = run.Error ?? "The assistant couldn't finish. Try again." });
        }
        yield return new StreamEvent("done", new { status = run.Status });
    }
}
