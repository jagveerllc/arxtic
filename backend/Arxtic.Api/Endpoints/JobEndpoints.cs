using System.Runtime.CompilerServices;
using System.Security.Claims;
using Arxtic.Api.SignIn;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.RateLimits;

namespace Arxtic.Api.Endpoints;

public static class JobEndpoints
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/jobs/{jobId:guid}/stream", Follow).RequireAuthorization().LimitStreams();
    }

    /// <summary>What one person can follow at once (CONTRACTS C11): jobs and the assistant's answers together.</summary>
    internal static void LimitStreams(this RouteHandlerBuilder stream) => stream.Limit("streams", perMinute: 120, atOnce: 10);

    /// <param name="Message">Why the job ended as it did.</param>
    /// <param name="Progress">For a job that counts what it does (an archive's, C48.5).</param>
    private sealed record JobUpdate(Guid JobId, JobKind Kind, Guid? SectionId, Guid? RunId, Guid? SuggestionId, string? Message, JobProgress? Progress);

    /// <summary>
    /// A job's progress (CONTRACTS C11), for the members of the workspace its target belongs to who may read the document it works on.
    /// A job no handler knows has no workspace, so nobody sees it.
    /// </summary>
    private static async Task<IResult> Follow(
        Guid jobId, ClaimsPrincipal principal, IUserRepository users, IAccessControlService access, IUpdateJobRepository jobs,
        IEnumerable<IJobHandler> handlers, IDocumentAccessResolver documents, IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        var sub = principal.RequireSubject();
        var user = await users.GetBySubAsync(sub, ct);
        var job = await jobs.GetByIdAsync(jobId, ct);
        var handler = job is null ? null : handlers.FirstOrDefault(h => h.CanRun(job));
        var workspaceId = handler is null ? null : await handler.GetWorkspaceIdAsync(job!, ct);
        var membership = user is null || workspaceId is not { } id ? null : await access.GetMembershipAsync(user.Id, id, ct);
        if (membership is null)
            throw new RuleException(404, "Job not found.");
        membership.Workspace.PlanAt(clock).RequireIncluded();
        if (await handler!.GetDocumentIdAsync(job!, ct) is { } document && await documents.ResolveAsync(sub, document, ct) is null)
            throw new RuleException(404, "Job not found.");
        return new EventStream(UpdatesAsync(jobId, scopes, ct));
    }

    /// <summary>
    /// <c>queued</c>, then the job's phase while it runs, then <c>succeeded</c>, <c>no_change</c>, <c>skipped</c> or
    /// <c>failed</c>: how things are now, and each change until the job ends.
    /// </summary>
    private static async IAsyncEnumerable<StreamEvent> UpdatesAsync(
        Guid jobId, IServiceScopeFactory scopes, [EnumeratorCancellation] CancellationToken ct)
    {
        (string? Name, JobProgress? Progress) sent = default;
        while (true)
        {
            // A scope of its own each time: a context gives back what it read before.
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var job = await services.GetRequiredService<IUpdateJobRepository>().GetByIdAsync(jobId, ct)
                      ?? throw new RuleException(404, "Job not found.");
            var handler = services.GetServices<IJobHandler>().FirstOrDefault(h => h.CanRun(job));
            var now = (Name: NameOf(job), Progress: handler is null ? null : await handler.GetProgressAsync(job, ct));
            if (now != sent)
            {
                var section = job.Kind == JobKind.RunSection;
                var run = section ? await services.GetRequiredService<ISectionRunRepository>().GetLatestByJobAsync(job.Id, ct) : null;
                var message = run?.Error ?? (job.Status == UpdateJobStatus.Failed ? job.ErrorMessage : null);
                yield return new StreamEvent(now.Name,
                    new JobUpdate(job.Id, job.Kind, section ? job.TargetId : null, run?.Id, run?.SuggestionId, message, now.Progress));
                sent = now;
            }
            if (job.Status is UpdateJobStatus.Done or UpdateJobStatus.Failed or UpdateJobStatus.Canceled)
                yield break;
            await Task.Delay(PollInterval, ct);
        }
    }

    private static string NameOf(UpdateJob job) => job.Status switch
    {
        UpdateJobStatus.Queued => "queued",
        UpdateJobStatus.Running => job.Phase ?? "running",
        UpdateJobStatus.Done => job.Phase is "no_change" or "skipped" or "failed" ? job.Phase : "succeeded",
        _ => "failed"
    };
}
