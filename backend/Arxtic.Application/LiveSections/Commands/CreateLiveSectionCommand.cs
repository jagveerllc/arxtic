using Jagveer.Platform.Contracts.Problems;
using System.Globalization;
using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Runtime.Ai;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Commands;

/// <summary>A rhythm as a request gives it: <c>time</c> is <c>HH:mm</c>; a missing time zone is UTC.</summary>
public sealed record RhythmRequest(RhythmKind Kind, string? Time, DayOfWeek? Weekday, string? Timezone)
{
    /// <exception cref="ArgumentException">A time that isn't HH:mm, a missing time or weekday, or an unknown time zone.</exception>
    public SectionRhythm ToRhythm()
    {
        TimeOnly? time = null;
        if (!string.IsNullOrWhiteSpace(Time))
        {
            if (!TimeOnly.TryParseExact(Time.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new RuleException(400, $"Rhythm time must be HH:mm (24-hour), not '{Time}'.");
            time = parsed;
        }
        return new SectionRhythm(Kind, time, Weekday, Timezone);
    }
}

/// <summary>
/// Where a new section goes (CONTRACTS C12): around existing top-level blocks (<see cref="WrapBlocks"/>), as a new
/// section after a block (<see cref="AfterBlock"/>; neither puts it at the end), or the editor inserts the node
/// itself once it has the id (<see cref="ClientInserted"/>, the "Keep this current" flow).
/// </summary>
public sealed record SectionPlacementRequest(IReadOnlyList<string>? WrapBlocks, string? AfterBlock, bool? ClientInserted)
{
    public bool IsClientInserted => ClientInserted == true;
    public bool Wraps => WrapBlocks is { Count: > 0 };
}

/// <summary>
/// Creates a live section in a document (Members and above, the document outside the trash), within the workspace's
/// <c>live_sections</c> limit (402 <c>limit-reached</c>). The collab service wraps or inserts its node, unless the
/// editor does (<c>clientInserted</c>); a new section without placement holds a placeholder paragraph for its first
/// fill. With inputs it runs once at once (<see cref="TriggerType.FirstFill"/>). A missing title is taken from the
/// first heading it wraps, else "Live section".
/// <para>
/// If the collab service refuses the placement (a 4xx), the section is removed again. If it doesn't answer (503, a
/// timeout, a cancel), the placement may still have happened: the section stays, not placed, and the placement sweep
/// places it when its node appears (or detaches it when none does within 10 minutes). Either way its first fill is
/// queued; a sweep that places it during the request doesn't change the answer.
/// </para>
/// </summary>
public sealed record CreateLiveSectionCommand(
    string Sub,
    string WorkspaceSlug,
    Guid DocumentId,
    string? Title,
    string? Instruction,
    LiveSectionMode? Mode,
    ChangesMode? Changes,
    RhythmRequest? Rhythm,
    AddPosition? AddPosition,
    IReadOnlyList<SectionInputRequest>? Inputs,
    SectionPlacementRequest? Placement,
    string? Model = null) : IRequest<LiveSectionView>;

public sealed class CreateLiveSectionCommandValidator : AbstractValidator<CreateLiveSectionCommand>
{
    public CreateLiveSectionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Title).MaximumLength(LiveSection.MaxTitleLength);
        RuleFor(x => x.Instruction).MaximumLength(LiveSection.MaxInstructionLength);
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.Changes).IsInEnum();
        RuleFor(x => x.AddPosition).IsInEnum();
        RuleFor(x => x.Inputs).Must(i => i is null || i.Count <= LiveSection.MaxInputs)
            .WithMessage($"A section reads at most {LiveSection.MaxInputs} inputs.");
        RuleFor(x => x.Placement).Must(p => p is null || Count(p) <= 1)
            .WithMessage("Give one placement: wrapBlocks, afterBlock or clientInserted.");
        RuleFor(x => x.Placement!.WrapBlocks).Must(b => b!.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 100) && b!.Count <= 500)
            .When(x => x.Placement?.WrapBlocks is not null)
            .WithMessage("wrapBlocks holds at most 500 block ids.");
    }

    private static int Count(SectionPlacementRequest placement) =>
        (placement.Wraps ? 1 : 0) + (string.IsNullOrWhiteSpace(placement.AfterBlock) ? 0 : 1) + (placement.IsClientInserted ? 1 : 0);
}

public sealed class CreateLiveSectionCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    SectionInputs inputs,
    ICollabClient collab,
    IUpdateJobRepository jobs,
    LiveSectionViewBuilder views,
    AiModels models,
    TimeProvider time,
    ILogger<CreateLiveSectionCommandHandler> logger) : IRequestHandler<CreateLiveSectionCommand, LiveSectionView>
{
    public const string DefaultTitle = "Live section";

    /// <summary>What a new, empty section holds until its first fill (the run prompt knows to replace it).</summary>
    public const string PlaceholderMarkdown = "_Arxtic fills this in._";

    public async Task<LiveSectionView> Handle(CreateLiveSectionCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);
        LiveSectionAccess.RequireEditable(document);

        var placement = request.Placement ?? new SectionPlacementRequest(null, null, null);
        var now = time.GetUtcNow().UtcDateTime;
        var section = new LiveSection(
            document.Id,
            caller.Workspace.Id,
            string.IsNullOrWhiteSpace(request.Title) ? DefaultTitle : request.Title,
            request.Instruction,
            request.Mode ?? LiveSectionMode.KeepCurrent,
            request.Changes ?? ChangesMode.AskFirst,
            request.Rhythm?.ToRhythm() ?? SectionRhythm.OnChange(),
            request.AddPosition ?? AddPosition.Top,
            caller.User.Id,
            now,
            placedAt: null);
        // A new section has no dependents yet, so its upstream inputs can't make a cycle.
        section.SetInputs(await inputs.ResolveAsync(caller.Workspace.Id, document.Id, request.Inputs, cancellationToken), now);
        if (!string.IsNullOrEmpty(request.Model))
            section.SetModel(models.Choose(request.Model).Id, now);

        var workspaceEntitlements = caller.Workspace.PlanAt(time);
        await sections.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            workspaceEntitlements.RequireRoom(
                EntitlementKeys.Limits.LiveSections, await sections.CountInWorkspaceAsync(caller.Workspace.Id, ct));
            await sections.AddAsync(section, ct);
            // Its first fill writes the newest entries of its starting snapshots and passes over the rest (C11).
            await sections.SaveChangesAsync(ct);
        }, cancellationToken);

        Exception? unanswered = null;
        if (!placement.IsClientInserted)
            unanswered = await PlaceAsync(section, document, placement, string.IsNullOrWhiteSpace(request.Title), now, cancellationToken);

        if (section.SourceIds().Any() || section.UpstreamSectionIds().Any())
        {
            // A first fill waits for a section that isn't placed yet.
            var delay = section.PlacedAt is null ? SectionRunPolicy.ClientInsertDelay : TimeSpan.Zero;
            await jobs.EnqueueAsync(
                new UpdateJob(JobKind.RunSection, section.Id, TriggerType.FirstFill, now + delay, caller.User.Id), CancellationToken.None);
        }
        if (unanswered is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unanswered);

        logger.LogInformation("Created live section {SectionId} in document {DocumentId} ({Mode}, {Placement})",
            section.Id, document.Id, section.Mode, placement.IsClientInserted ? "client" : placement.Wraps ? "wrap" : "insert");
        return await views.ViewAsync(section, cancellationToken);
    }

    /// <summary>
    /// Asks the collab service to wrap or insert the node, and marks the section placed. A refusal removes the section
    /// and throws the collab service's problem. A failure that leaves it unknown whether the node went in is returned,
    /// for the request to answer once the section is kept, unplaced.
    /// </summary>
    private async Task<Exception?> PlaceAsync(
        LiveSection section, Document document, SectionPlacementRequest placement, bool titleFromHeading, DateTime now,
        CancellationToken cancellationToken)
    {
        Projection projection;
        try
        {
            projection = await collab.AddLiveSectionAsync(document.Id, new CollabLiveSectionRequest(
                section.Id,
                placement.Wraps ? placement.WrapBlocks : null,
                placement.Wraps || string.IsNullOrWhiteSpace(placement.AfterBlock) ? null : placement.AfterBlock,
                placement.Wraps ? null : PlaceholderMarkdown), cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            logger.LogWarning("Collab service refused to place live section {SectionId}; removing it: {Message}", section.Id, refusal.Message);
            await sections.DeleteAsync(section, CancellationToken.None);
            await sections.SaveChangesAsync(CancellationToken.None);
            throw PlacementProblem(refusal);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Collab service didn't answer placing live section {SectionId}; keeping it unplaced: {Message}", section.Id, ex.Message);
            return ex;
        }

        var heading = titleFromHeading ? FirstHeading(projection, section.Id) : null;
        try
        {
            // The placement sweep may place the section at the same moment: this applies to its newest version.
            await SectionWrites.SaveAsync(sections, [section], s =>
            {
                s.MarkPlaced(now);
                if (heading is not null)
                    s.Rename(heading, now);
            }, cancellationToken);
        }
        catch (ConflictException)
        {
            // It kept changing: the sweep has placed it; the title stays as given.
            logger.LogInformation("Live section {SectionId} was placed by the sweep meanwhile", section.Id);
        }
        return null;
    }

    private static string? FirstHeading(Projection projection, Guid sectionId)
    {
        var blocks = projection.Section(sectionId)?.Blocks.ToHashSet(StringComparer.Ordinal) ?? [];
        var text = projection.Outline.FirstOrDefault(o => blocks.Contains(o.Block))?.Text.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length <= LiveSection.MaxTitleLength ? text : text[..LiveSection.MaxTitleLength];
    }

    /// <summary>Blocks that aren't top-level, adjacent or there any more are a conflict with the document as it is now.</summary>
    internal static Exception PlacementProblem(CollabRequestException refusal) => refusal.Kind == CollabErrorKind.Conflict
        ? new CollabRejectedException(CollabRejectedException.DocumentConflict, "Document changed", 409,
            "The section couldn't be placed: " + Cut(refusal.Detail))
        : refusal.ToProblem();

    private static string Cut(string detail) =>
        string.IsNullOrWhiteSpace(detail) ? "the blocks aren't where they were."
        : detail.Length <= CollabRejectedException.MaxReasonLength ? detail.Trim()
        : TextCut.Prefix(detail.Trim(), CollabRejectedException.MaxReasonLength) + "…";
}
