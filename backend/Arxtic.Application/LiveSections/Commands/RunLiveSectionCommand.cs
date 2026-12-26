using Arxtic.Application.Documents;
using Arxtic.Application.Common;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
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

namespace Arxtic.Application.LiveSections.Commands;

/// <summary>
/// What <c>POST sections/{sid}/run</c> returns: the job whose progress <c>/api/jobs/{jobId}/stream</c> shows.
/// <see cref="FollowUp"/> means that job was already running, and another run follows it.
/// </summary>
public sealed record SectionRunRequested(Guid JobId, bool FollowUp = false);

/// <summary>
/// "Update now" (Members and above): queues a manual run of the section, even a paused one. On a Watch section it is
/// "Suggest an update": one Keep current pass, as a suggestion. A queued run is taken over (brought forward, and
/// charged to the caller). A running one is returned with <c>followUp</c>: the request is recorded as the section's
/// pending change, and runs when it finishes.
/// <para>
/// A run that needs the model is refused up front, before anything is queued: 503 when AI is off on the server, 402
/// <c>feature-not-included</c> when the plan lacks <c>ai</c>, 402 <c>limit-reached</c> (<c>model_calls_per_day</c>)
/// at the workspace's daily cap (<see cref="ModelCallCaps"/>), and 402 <c>usage-limit</c>
/// when the workspace has no usage left for about <see cref="AiTokenEstimate.BeforePrompt"/> tokens. A detached section is
/// 409 <c>section-detached</c>, and a paused one is 402 <c>limit-reached</c> while the other sections fill the
/// <c>live_sections</c> limit, as resuming it would be.
/// </para>
/// </summary>
public sealed record RunLiveSectionCommand(string Sub, string WorkspaceSlug, Guid SectionId, bool RequireReview = false) : IRequest<SectionRunRequested>;

public sealed class RunLiveSectionCommandValidator : AbstractValidator<RunLiveSectionCommand>
{
    public RunLiveSectionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class RunLiveSectionCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    IUpdateJobRepository jobs,
    ModelCallCaps modelCalls,
    IUsageMeter usage,
    AiModels models,
    IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<RunLiveSectionCommandHandler> logger) : IRequestHandler<RunLiveSectionCommand, SectionRunRequested>
{
    public async Task<SectionRunRequested> Handle(RunLiveSectionCommand request, CancellationToken cancellationToken)
    {
        var (caller, section, document) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.EditContent, cancellationToken);
        LiveSectionAccess.RequireEditable(document);
        if (request.RequireReview && section.Changes == ChangesMode.ApplyAutomatically)
            throw new RuleException(403, "Running an automatic section requires permission to apply edits.");
        if (section.Status == LiveSectionStatus.Detached)
            throw new SectionDetachedException();
        // A paused section runs only when it could be resumed, whatever paused it: the other sections that aren't
        // detached must be below the live_sections limit (402 limit-reached). Otherwise pausing sections, detaching
        // them, creating one and undoing would leave runnable sections past the limit.
        if (section.Paused)
            caller.Workspace.PlanAt(time).RequireRoom(
                EntitlementKeys.Limits.LiveSections, await sections.CountInWorkspaceAsync(caller.Workspace.Id, cancellationToken) - 1);

        var needsModel = SectionRunPolicy.NeedsModel(section, TriggerType.Manual);
        if (needsModel)
        {
            if (!models.Enabled)
                throw new FeatureDisabledException("ai");
            caller.Workspace.PlanAt(time).Require(EntitlementKeys.Features.Ai);
            await modelCalls.RequireBelowAsync(caller.Workspace.Id, ModelCaller.LiveSections, cancellationToken);
        }

        var now = time.GetUtcNow().UtcDateTime;
        async Task<SectionRunRequested> FollowUpAsync(UpdateJob running)
        {
            if (section.Paused)
                throw new ConflictException("This paused section is already running. Wait for it to finish or resume the section.");
            // It may have read the inputs already: a run follows it, for this request.
            await SectionWrites.SaveAsync(sections, [section],
                s => s.MarkInputsChanged(TriggerType.Manual, now, options.Value.Debounce, caller.User.Id), cancellationToken);
            logger.LogInformation("Live section {SectionId} is running ({JobId}); Update now by {UserId} follows it", section.Id, running.Id, caller.User.Id);
            return new SectionRunRequested(running.Id, FollowUp: true);
        }

        var active = await jobs.GetActiveAsync(JobKind.RunSection, section.Id, cancellationToken);
        if (active is { Status: UpdateJobStatus.Running })
            return await FollowUpAsync(active);

        var job = new UpdateJob(JobKind.RunSection, section.Id, TriggerType.Manual, now, caller.User.Id);
        if (needsModel)
        {
            // Asks whether there is usage left, so that nothing is queued when there isn't. The run holds what it needs.
            var expected = (models.Find(section.AiModel) ?? models.Default).Reserve(AiTokenEstimate.TypicalPrompt, AiTokenEstimate.MaxOutputTokens);
            await using var check = await usage.ReserveTokensAsync(caller.Workspace, caller.User.Sub, expected, $"section-check:{job.Id}", cancellationToken);
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var queued = await jobs.EnqueueAsync(job, cancellationToken, merge: false);
            if (queued.Status == UpdateJobStatus.Running)
                return await FollowUpAsync(queued);
            if (queued.Id != job.Id)
            {
                queued.MergeRequest(TriggerType.Manual, now, caller.User.Id);
                if (!await jobs.TrySaveChangesAsync(cancellationToken))
                    continue;
            }
            logger.LogInformation("Queued a manual run {JobId} of live section {SectionId} for user {UserId}", queued.Id, section.Id, caller.User.Id);
            return new SectionRunRequested(queued.Id);
        }
        throw new ConflictException("The queued run changed while you requested it. Try again.");
    }
}
