using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Domain.Assistant;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Assistant;

/// <summary>
/// Starts an assistant request (CONTRACTS C28.5): <c>ask</c>, <c>refine</c> or <c>suggest_sections</c> on a document
/// (<see cref="DocumentId"/>), or a <c>draft</c> in a project (<see cref="ProjectId"/>). It runs in this API process's
/// queue; the answer is the run's ID (202).
/// <list type="bullet">
/// <item><b>Who.</b> A member whose level on the document is Edit (a draft: who may edit the project's content);
/// Viewers and guests never (403 or 404), and never on a document in the trash (409).</item>
/// <item><b>Gates.</b> AI off, or <c>Assistant:Enabled=false</c>: 404 <c>feature-disabled</c>. A plan without <c>ai</c>: 402
/// <c>feature-not-included</c>. The workspace's daily cap: 402 <c>limit-reached</c>.</item>
/// <item><b>Limits.</b> <c>Assistant:RequestsPerHour</c> per person, one running request per person, and this process's
/// queue: 429 <c>rate-limited</c> with <c>Retry-After</c>.</item>
/// <item><b>Input.</b> A prompt of at most 4,000 characters; for refine a selection of 1 to 40 block IDs; at most 5
/// chosen sources; <see cref="PreviousRunId"/> one of the person's own runs on the same document; <see cref="Model"/>
/// empty (the server's default) or one of the models it offers (C51), else 400.</item>
/// </list>
/// </summary>
public sealed record StartAssistantRunCommand(
    string Sub,
    string WorkspaceSlug,
    AssistantMode Mode,
    string Prompt,
    Guid? DocumentId,
    Guid? ProjectId,
    IReadOnlyList<string>? Selection,
    IReadOnlyList<Guid>? SourceIds,
    Guid? PreviousRunId,
    string? Model = null) : IRequest<Guid>;

public sealed class StartAssistantRunCommandValidator : AbstractValidator<StartAssistantRunCommand>
{
    public StartAssistantRunCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.Mode).NotEqual(AssistantMode.Workspace).WithMessage("A question to the whole workspace is asked with POST /ask.");
        RuleFor(x => x.Prompt).NotEmpty().WithMessage("Ask the assistant something.")
            .MaximumLength(AssistantRun.MaxPromptLength).WithMessage($"A request is at most {AssistantRun.MaxPromptLength} characters.");
        RuleFor(x => x.DocumentId).NotNull().When(x => x.Mode != AssistantMode.Draft).WithMessage("A document is required.");
        RuleFor(x => x.ProjectId).NotNull().When(x => x.Mode == AssistantMode.Draft).WithMessage("A draft needs the project it goes into.");
        RuleFor(x => x.DocumentId).Null().When(x => x.Mode == AssistantMode.Draft).WithMessage("A draft writes a new document.");
        RuleFor(x => x.Selection).NotEmpty().When(x => x.Mode == AssistantMode.Refine).WithMessage("Select the text to refine.");
        RuleFor(x => x.Selection!.Count).LessThanOrEqualTo(AssistantOptions.MaxSelectionBlocks).When(x => x.Selection is not null)
            .WithMessage($"Select at most {AssistantOptions.MaxSelectionBlocks} blocks.");
        RuleForEach(x => x.Selection).NotEmpty().MaximumLength(100).When(x => x.Selection is not null);
        RuleFor(x => x.SourceIds!.Count).LessThanOrEqualTo(AssistantOptions.MaxChosenSources).When(x => x.SourceIds is not null)
            .WithMessage($"Choose at most {AssistantOptions.MaxChosenSources} sources.");
    }
}

public sealed class StartAssistantRunCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentAccessResolver resolver,
    IAssistantRunRepository runs,
    AssistantAdmission admission,
    AiModels models,
    IOptions<AssistantOptions> options,
    TimeProvider time,
    ILogger<StartAssistantRunCommandHandler> logger) : IRequestHandler<StartAssistantRunCommand, Guid>
{
    public async Task<Guid> Handle(StartAssistantRunCommand request, CancellationToken cancellationToken)
    {
        if (!models.Enabled || !options.Value.Enabled)
            throw new FeatureDisabledException("assistant");

        User user;
        Workspace workspace;
        Guid? documentId = null;
        Guid? projectId = null;
        if (request.Mode == AssistantMode.Draft)
        {
            var (requester, membership) = await ProjectAccess.RequireMembershipAsync(
                users, access, request.Sub, request.ProjectId!.Value, WorkspacePermission.EditContent, cancellationToken);
            if (!string.Equals(membership.Workspace.Slug, request.WorkspaceSlug, StringComparison.Ordinal))
                throw new RuleException(404, "Project not found.");
            (user, workspace, projectId) = (requester, membership.Workspace, membership.Project.Id);
        }
        else
        {
            var caller = await DocumentAccess.RequireAsync(
                resolver, request.Sub, request.WorkspaceSlug, request.DocumentId!.Value, WorkspacePermission.EditContent, cancellationToken);
            if (!caller.CanEdit)
                throw new RuleException(403, "The assistant works on documents you can edit.");
            LiveSectionAccess.RequireEditable(caller.Document);
            (user, workspace, documentId) = (caller.User, caller.Workspace, caller.Document.Id);
        }

        await admission.AdmitAsync(workspace.Id, user.Id, user.Sub, "the assistant", cancellationToken);

        if (request.PreviousRunId is { } previousId)
        {
            var previous = await runs.ReadAsync(previousId, cancellationToken);
            if (previous is null || previous.UserId != user.Id || previous.WorkspaceId != workspace.Id
                || (previous.DocumentId ?? previous.CreatedDocumentId) != documentId)
                throw new RuleException(404, "The earlier request wasn't found.");
        }

        var run = new AssistantRun(Guid.NewGuid(), workspace.Id, user.Id, documentId, projectId, request.Mode, request.Prompt.Trim(),
            request.PreviousRunId, time.GetUtcNow().UtcDateTime);
        run.RecordModel(models.Choose(request.Model).Id);
        var start = new AssistantStart(run.Id, user.Id, request.Selection?.Distinct(StringComparer.Ordinal).ToList() ?? [],
            request.SourceIds?.Distinct().ToList() ?? []);
        await admission.EnqueueAsync(run, start, cancellationToken);
        logger.LogInformation("Assistant request {RunId} ({Mode}) by user {UserId} in workspace {WorkspaceId}", run.Id, request.Mode, user.Id, workspace.Id);
        return run.Id;
    }
}

/// <summary>
/// What every assistant request goes through once the caller's access is settled (C28.5, C49.4): the gates (the
/// <c>ai</c> feature and who is charged, the workspace's daily cap), the person's limits (<c>Assistant:RequestsPerHour</c>,
/// one running request), then this process's queue. The caps don't hold where usage is unlimited.
/// </summary>
public sealed class AssistantAdmission(
    Purchases purchases,
    IAssistantRunRepository runs,
    AiGenerationGate gate,
    ModelCallCaps modelCalls,
    AssistantQueue queue,
    IOptions<AssistantOptions> options,
    TimeProvider time)
{
    /// <summary>The name of the assistant in <c>Commerce:Resources</c>, where a deployment can sell it on its own.</summary>
    public const string PurchasedPart = "assistant";

    /// <exception cref="ProblemException">402 (no <c>ai</c>, the daily cap) or 429 (the person's limits).</exception>
    public async Task AdmitAsync(Guid workspaceId, Guid userId, string accountSub, string purpose, CancellationToken cancellationToken)
    {
        // The ai feature and the product (402), and who is charged: the person asking.
        var workspace = (await gate.AuthorizeAsync(workspaceId, purpose, userId, cancellationToken)).Workspace;
        await modelCalls.RequireBelowAsync(workspace, ModelCaller.Assistant, cancellationToken);
        await purchases.RequireAsync(PurchasedPart, accountSub, cancellationToken);

        var now = time.GetUtcNow().UtcDateTime;
        if (!workspace.PlanAt(time).UsageUnlimited
            && await runs.CountStartedSinceAsync(userId, now.AddHours(-1), cancellationToken) >= options.Value.RequestsPerHour)
            throw new AssistantRateLimitedException(
                $"You've made {options.Value.RequestsPerHour} assistant requests in the last hour, the most this server allows. Try again later.", 600);
        if (await runs.FindRunningAsync(userId, now - AssistantOptions.StaleAfter, cancellationToken) is { } running)
            throw AssistantRateLimitedException.StillRunning(running, workspaceId);
    }

    /// <summary>Stores the run and queues it in this process (429 when the person or the queue is busy).</summary>
    public async Task EnqueueAsync(AssistantRun run, AssistantStart start, CancellationToken cancellationToken)
    {
        switch (await queue.ReserveAsync(run.UserId, cancellationToken))
        {
            case AssistantQueue.Reservation.UserBusy:
                throw new AssistantRateLimitedException("Your last assistant request is still running. Wait for it, or stop it.", 5);
            case AssistantQueue.Reservation.Full:
                throw new AssistantRateLimitedException("The assistant is busy on this server. Try again in a few seconds.", 5);
        }
        try
        {
            await runs.AddAsync(run, cancellationToken);
            await runs.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            queue.Unreserve(run.UserId);
            throw;
        }
        queue.Enqueue(start);
    }
}

/// <summary>A run of the person's, in the route's workspace (404 otherwise, also for another member's run).</summary>
public sealed record GetAssistantRunQuery(string Sub, string WorkspaceSlug, Guid RunId) : IRequest<AssistantRunView>;

public sealed class GetAssistantRunQueryHandler(IUserRepository users, IAccessControlService access, IAssistantRunRepository runs)
    : IRequestHandler<GetAssistantRunQuery, AssistantRunView>
{
    public async Task<AssistantRunView> Handle(GetAssistantRunQuery request, CancellationToken cancellationToken) =>
        AssistantRunView.From(await AssistantRunAccess.RequireAsync(users, access, runs, request.Sub, request.WorkspaceSlug, request.RunId, cancellationToken));
}

/// <summary>
/// The person's own request still running in this workspace, on <paramref name="DocumentId"/> when given, or null: a
/// panel opened after a reload follows it again. Anyone else's requests are never found.
/// </summary>
public sealed record GetRunningAssistantRunQuery(string Sub, string WorkspaceSlug, Guid? DocumentId) : IRequest<AssistantRunView?>;

public sealed class GetRunningAssistantRunQueryHandler(
    IUserRepository users, IAccessControlService access, IAssistantRunRepository runs, TimeProvider time)
    : IRequestHandler<GetRunningAssistantRunQuery, AssistantRunView?>
{
    public async Task<AssistantRunView?> Handle(GetRunningAssistantRunQuery request, CancellationToken cancellationToken)
    {
        var member = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var since = time.GetUtcNow().UtcDateTime - AssistantOptions.StaleAfter;
        var run = await runs.FindRunningAsync(member.User.Id, since, cancellationToken);
        if (run is null || run.WorkspaceId != member.Workspace.Id)
            return null;
        if (request.DocumentId is { } documentId && run.DocumentId != documentId)
            return null;
        return AssistantRunView.From(run);
    }
}

/// <summary>Stops one of the person's running requests (204; a finished one is left as it is). What it used is metered.</summary>
public sealed record CancelAssistantRunCommand(string Sub, string WorkspaceSlug, Guid RunId) : IRequest;

public sealed class CancelAssistantRunCommandHandler(
    IUserRepository users, IAccessControlService access, IAssistantRunRepository runs, AssistantQueue queue, TimeProvider time)
    : IRequestHandler<CancelAssistantRunCommand>
{
    public async Task Handle(CancelAssistantRunCommand request, CancellationToken cancellationToken)
    {
        var view = await AssistantRunAccess.RequireAsync(users, access, runs, request.Sub, request.WorkspaceSlug, request.RunId, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            var run = await runs.GetByIdAsync(view.Id, cancellationToken) ?? throw new RuleException(404, "Assistant request not found.");
            if (!run.Cancel(time.GetUtcNow().UtcDateTime))
                break;
            try
            {
                await runs.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (ConflictException) when (attempt < 3)
            {
                // The run saved a step meanwhile: cancel what is there now.
            }
        }
        // Stops it now when it runs in this process; elsewhere it stops at its next step.
        queue.Cancel(view.Id);
    }
}

internal static class AssistantRunAccess
{
    public static async Task<AssistantRun> RequireAsync(
        IUserRepository users, IAccessControlService access, IAssistantRunRepository runs, string sub, string slug, Guid runId,
        CancellationToken cancellationToken)
    {
        var member = await WorkspaceAccess.RequireAsync(users, access, sub, slug, WorkspacePermission.Read, cancellationToken);
        var run = await runs.ReadAsync(runId, cancellationToken);
        if (run is null || run.UserId != member.User.Id || run.WorkspaceId != member.Workspace.Id)
            throw new RuleException(404, "Assistant request not found.");
        return run;
    }
}
