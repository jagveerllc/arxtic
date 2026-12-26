using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Commands;

/// <summary>
/// Changes a section's settings (Members and above): omitted fields stay as they are, and <see cref="Inputs"/>
/// replaces every input when given. <see cref="Status"/> pauses (<c>Paused</c>) or resumes (<c>Active</c>) it. An
/// upstream section that already reads this one, directly or through others, is refused (422
/// <c>dependency-cycle</c>); the check and the save run under the workspace's lock, so two requests can't each add
/// half of a cycle. Resuming a paused section checks the <c>live_sections</c> limit under the same lock (402
/// <c>limit-reached</c> when the others already fill it). A change to what a run produces (instruction, mode, add position, inputs) records a
/// <see cref="TriggerType.SettingsChange"/> charged to the editor: the section runs once at its rhythm (a Watch section
/// only notes its new inputs). A detached section is 409 <c>section-detached</c>. Any change is a review: the section's
/// deletion ledger starts again (C25.3). The changes apply to the section as stored when they're saved, so a run or a
/// check writing it meanwhile never makes the request fail (only one that keeps changing it: 409 <c>conflict</c>).
/// <see cref="Model"/> chooses the model its runs use (C51): empty for the server's default, otherwise one it offers
/// (400); it applies from the next run.
/// </summary>
public sealed record UpdateLiveSectionCommand(
    string Sub,
    string WorkspaceSlug,
    Guid SectionId,
    string? Title,
    string? Instruction,
    LiveSectionMode? Mode,
    ChangesMode? Changes,
    RhythmRequest? Rhythm,
    AddPosition? AddPosition,
    IReadOnlyList<SectionInputRequest>? Inputs,
    LiveSectionStatus? Status,
    bool RequireReview = false,
    bool FromTool = false,
    string? Model = null) : IRequest<LiveSectionView>;

public sealed class UpdateLiveSectionCommandValidator : AbstractValidator<UpdateLiveSectionCommand>
{
    public UpdateLiveSectionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
        RuleFor(x => x.Title).Must(t => t is null || !string.IsNullOrWhiteSpace(t)).WithMessage("Title can't be empty.")
            .MaximumLength(LiveSection.MaxTitleLength);
        RuleFor(x => x.Instruction).MaximumLength(LiveSection.MaxInstructionLength);
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.Changes).IsInEnum();
        RuleFor(x => x.AddPosition).IsInEnum();
        RuleFor(x => x.Inputs).Must(i => i is null || i.Count <= LiveSection.MaxInputs)
            .WithMessage($"A section reads at most {LiveSection.MaxInputs} inputs.");
        RuleFor(x => x.Status).Must(s => s is null or LiveSectionStatus.Active or LiveSectionStatus.Paused)
            .WithMessage("Status can be set to Active or Paused.");
    }
}

public sealed class UpdateLiveSectionCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    SectionInputs inputs,
    CycleDetectionService cycles,
    SectionChanges changes,
    LiveSectionViewBuilder views,
    AiModels models,
    Pipeline.Runs.DeletionLedger ledger,
    Microsoft.Extensions.Options.IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<UpdateLiveSectionCommandHandler> logger) : IRequestHandler<UpdateLiveSectionCommand, LiveSectionView>
{
    public async Task<LiveSectionView> Handle(UpdateLiveSectionCommand request, CancellationToken cancellationToken)
    {
        var (caller, section, document) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.EditContent, cancellationToken);
        LiveSectionAccess.RequireEditable(document);
        if (section.Status == LiveSectionStatus.Detached)
            throw new SectionDetachedException();
        // Empty goes back to the server's default.
        var model = string.IsNullOrEmpty(request.Model) ? request.Model : models.Choose(request.Model).Id;

        var now = time.GetUtcNow().UtcDateTime;
        var debounce = options.Value.Debounce;
        var rhythm = request.Rhythm?.ToRhythm();
        var specs = request.Inputs is null ? null : await inputs.ResolveAsync(caller.Workspace.Id, document.Id, request.Inputs, cancellationToken);
        var rerun = false;
        IReadOnlyList<LiveSectionInput> added = [];

        await sections.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            // The person's changes go onto the section as stored now, not as read above: runs, source checks and sweeps
            // write it without this lock. A conflict at the save reads it again and applies them again.
            section = await SectionWrites.SaveLatestAsync(sections, request.SectionId, async latest =>
            {
                if (latest.Status == LiveSectionStatus.Detached)
                    throw new SectionDetachedException();
                if (request.RequireReview && (request.Changes ?? latest.Changes) == ChangesMode.ApplyAutomatically)
                    throw new RuleException(403, "Updating an automatic section requires permission to apply edits.");
                rerun = latest.Update(
                    request.Title ?? latest.Title,
                    request.Instruction ?? latest.Instruction,
                    request.Mode ?? latest.Mode,
                    request.Changes ?? latest.Changes,
                    rhythm ?? latest.Rhythm,
                    request.AddPosition ?? latest.AddPosition,
                    now,
                    debounce);

                if (model is not null)
                    latest.SetModel(model, now);

                added = [];
                if (specs is not null)
                {
                    var upstream = specs.Where(s => s.Kind == SectionInputKind.Section).Select(s => s.TargetId).ToList();
                    if (upstream.Contains(latest.Id))
                        throw new DependencyCycleException(latest.Id);
                    if (await cycles.FindCycleAsync(caller.Workspace.Id, latest.Id, upstream, ct) is { } cycle)
                        throw new DependencyCycleException(cycle);
                    var before = latest.Inputs.ToHashSet();
                    rerun |= latest.SetInputs(specs, now);
                    added = latest.Inputs.Where(i => !before.Contains(i)).ToList();
                }

                switch (request.Status)
                {
                    case LiveSectionStatus.Paused:
                        latest.Pause(now);
                        break;
                    case LiveSectionStatus.Active when latest.Paused:
                        // A section that came back paused because the workspace was at its limit stays within it: the
                        // other sections that aren't detached must leave room (this one counts already).
                        caller.Workspace.PlanAt(time).RequireRoom(
                            EntitlementKeys.Limits.LiveSections, await sections.CountInWorkspaceAsync(caller.Workspace.Id, ct) - 1);
                        latest.Resume(now);
                        break;
                }

                if (rerun)
                    latest.MarkInputsChanged(TriggerType.SettingsChange, now, debounce, caller.User.Id);
            }, logger, ct);
            await changes.SeedItemsAsync(section, added, ct);
        }, cancellationToken);
        // A person reviewed the section's settings (a resume too): earlier direct deletions no longer count (C25.3).
        if (!request.FromTool)
            await ledger.ResetAsync([section.Id], cancellationToken);

        logger.LogInformation("Updated live section {SectionId} ({Status}{Rerun})", section.Id, section.Status, rerun ? ", runs again" : "");
        return await views.ViewAsync(section, cancellationToken);
    }
}
