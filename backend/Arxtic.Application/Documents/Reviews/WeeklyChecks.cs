using Arxtic.Application.Assistant;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Assistant;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// Weekly checks (CONTRACTS C12.3): queues one <see cref="JobKind.CheckDocument"/> job at a time, and at most one an hour,
/// in each workspace that has a document to check. So a big project's first round is spread over days, and its live
/// sections never wait behind it. Nothing is queued while AI or the assistant is off, the workspace's plan lacks <c>ai</c>
/// or its background work reached the daily cap.
/// </summary>
public sealed class WeeklyCheckSweep(
    IDocumentReviewRepository reviews,
    IUpdateJobRepository jobs,
    IWorkspaceRepository workspaces,
    ModelCallCaps modelCalls,
    IOptions<AiOptions> ai,
    IOptions<AssistantOptions> assistant,
    TimeProvider time) : IScheduledSweep
{
    public string Name => "weekly checks";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (!ai.Value.Enabled || !assistant.Value.Enabled)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var due in await reviews.ListChecksDueAsync(now, cancellationToken))
        {
            if (await workspaces.GetByIdAsync(due.WorkspaceId, cancellationToken) is { } workspace
                && workspace.PlanAt(time).HasFeature(EntitlementKeys.Features.Ai)
                && !await modelCalls.ReachedAsync(workspace.Id, ModelCaller.LiveSections, cancellationToken))
                await jobs.EnqueueAsync(new UpdateJob(JobKind.CheckDocument, due.DocumentId, TriggerType.Schedule, now), cancellationToken);
        }
    }
}

/// <summary>
/// Checks one document as the assistant does when somebody asks for it (<see cref="AssistantMode.Check"/>), for the
/// workspace's Owner. The request itself isn't kept: what it corrects waits as a suggestion, and the job says when the
/// document was last checked.
/// </summary>
public sealed class CheckDocumentJobHandler(
    AssistantRunner runner, IDocumentRepository documents, AiGenerationGate gate, TimeProvider time) : IJobHandler
{
    private const string Request =
        "Check everything the document says outside its live sections, which keep themselves current. Correct only what a source contradicts.";

    public bool CanRun(UpdateJob job) => job.Kind == JobKind.CheckDocument;

    public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        if (await documents.GetByIdAsync(job.TargetId, cancellationToken) is not { IsTrashed: false } document)
            return;
        var run = new AssistantRun(Guid.NewGuid(), document.WorkspaceId, await PayerAsync(document, cancellationToken), document.Id, null,
            AssistantMode.Check, Request, null, time.GetUtcNow().UtcDateTime);
        await runner.RunAsync(run, new AssistantStart(run.Id, run.UserId, [], [], Unasked: true), CancellationToken.None, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (run.Status != AssistantRunStatus.Succeeded)
            throw new JobFailedException(run.Error ?? AssistantRunner.StoppedMessage);
    }

    public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) =>
        (await documents.GetByIdAsync(job.TargetId, cancellationToken))?.WorkspaceId;

    public Task<Guid?> GetDocumentIdAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<Guid?>(job.TargetId);

    private async Task<Guid> PayerAsync(Document document, CancellationToken cancellationToken)
    {
        try
        {
            return (await gate.AuthorizeAsync(document.WorkspaceId, $"weekly check of document {document.Id}", null, cancellationToken)).AttributedTo.Id;
        }
        catch (GenerationSkippedException skipped)
        {
            throw new JobFailedException(skipped.Message);
        }
    }
}
