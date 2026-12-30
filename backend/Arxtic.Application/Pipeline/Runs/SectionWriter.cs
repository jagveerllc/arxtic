using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// Whether a run may ask the model: <see cref="Scope"/> when it may, else why not. <see cref="Later"/>: the run's change
/// waits until it may (AI is available, the workspace is under its daily cap).
/// </summary>
public sealed record ModelAccess(GenerationScope? Scope, string? Refusal = null, bool Later = false);

/// <summary>
/// What a run asks the model to write. <see cref="Entries"/> are the entries an Add new items run tells the model to add;
/// a <see cref="FirstFill"/> may only write into placeholders or after the title heading (C8); with
/// <see cref="SuggestOnly"/> nothing it writes is applied directly.
/// </summary>
public sealed record SectionAssignment(
    LiveSection Section, Document Document, SectionRun Run, Guid? RequestedByUserId, GenerationScope Scope, Projection Projection,
    IReadOnlyList<SectionBlock> Blocks, GatheredInputs Inputs, SectionMode Mode, IReadOnlyList<LiveSectionItem> Entries, bool FirstFill,
    bool SuggestOnly);

/// <summary>
/// What the model wrote, checked: the edits to send, or why there is <see cref="Nothing"/> to change. Its usage stays
/// reserved until <see cref="Charge"/>; undone, it costs nothing.
/// </summary>
public sealed class SectionDraft(UsageHold hold, long tokens, bool stillRejected) : IAsyncDisposable
{
    public string Summary { get; init; } = "";
    public IReadOnlyList<PlannedEdit> Edits { get; init; } = [];
    public string? Nothing { get; init; }
    public string? WaitForAi { get; init; }

    /// <summary>The inputs still say something people rejected.</summary>
    public bool StillRejected { get; } = stillRejected;

    public void Charge() => hold.Use(tokens);

    public ValueTask DisposeAsync() => hold.DisposeAsync();
}

/// <summary>
/// The model's part of a section run (CONTRACTS C8, C11): whether it may be asked, what it reads (long sources digested),
/// its block patch, and which of the edits may apply directly.
/// </summary>
public sealed class SectionWriter(
    AiGenerationGate gate,
    IRateLimitService rateLimit,
    ModelCallCaps modelCalls,
    RejectedChanges rejected,
    ISourceDigest digest,
    ISectionPromptBuilder prompts,
    IAiClient ai,
    IPatchValidator validator,
    AiModels models,
    TimeProvider clock,
    IOptions<LiveSectionsOptions> options)
{
    private readonly int _sourceTokenBudget = options.Value.SourceTokenBudget;
    private string DailyLimitMessage => $"{modelCalls.Sentence(ModelCaller.LiveSections)} The update waits until after midnight UTC.";

    /// <summary>
    /// Without AI, from either cause, or at the workspace's daily cap, the run's change waits (C11, "Runs that need the
    /// model in a workspace without AI"): never Failed, never Failing.
    /// </summary>
    /// <exception cref="RuleException">429: today's updates of this section are used up.</exception>
    public async Task<ModelAccess> AuthorizeAsync(LiveSection section, Guid? requestedByUserId, CancellationToken cancellationToken)
    {
        if (!models.Enabled)
            return new ModelAccess(null, "AI is off on this server.", Later: true);
        GenerationScope scope;
        try
        {
            scope = await gate.AuthorizeAsync(section.WorkspaceId, $"section {section.Id}", requestedByUserId, cancellationToken);
        }
        catch (FeatureNotIncludedException)
        {
            return new ModelAccess(null, "AI generation isn't included in this workspace's plan.", Later: true);
        }
        catch (GenerationSkippedException ex)
        {
            return new ModelAccess(null, ex.Message);
        }
        if (await modelCalls.ReachedAsync(scope.Workspace, ModelCaller.LiveSections, cancellationToken))
            return new ModelAccess(null, DailyLimitMessage, Later: true);
        if (!scope.Workspace.PlanAt(clock).UsageUnlimited && !await rateLimit.CanGenerateAsync(requestedByUserId, section.Id, cancellationToken))
            throw new RuleException(429, requestedByUserId is null
                ? "Today's limit of scheduled AI updates of this section was reached (counted per section, per day)."
                : "Today's limit of AI updates of this section by the person who asked was reached (counted per person, per section, per day).");
        return new ModelAccess(scope);
    }

    /// <summary>
    /// Asks the model for a block patch and checks it. The usage is reserved before any model call, the source digests
    /// included, and charged only once the run did something with the answer: a run that fails, or that has to run
    /// again, is free.
    /// </summary>
    public async Task<SectionDraft> WriteAsync(SectionAssignment assignment, CancellationToken cancellationToken)
    {
        var (section, blocks, inputs) = (assignment.Section, assignment.Blocks, assignment.Inputs);
        var held = await rejected.InForceAsync(section, blocks, inputs, cancellationToken);
        // The model chosen for the section (C51) while the server offers it, else the default.
        var model = models.Find(section.AiModel) ?? models.Default;
        var expected = model.Reserve(AiTokenEstimate.Of(EstimatePromptChars(section, blocks, inputs)), AiTokenEstimate.MaxOutputTokens);
        // Refused, it stops the run before any model call.
        var hold = await gate.ReserveAsync(assignment.Scope, assignment.Run.Id, expected, cancellationToken);
        try
        {
            // The attempt counts against the rate limit and the workspace's daily cap, whatever the calls do.
            await rateLimit.IncrementAsync(assignment.RequestedByUserId, section.Id, CancellationToken.None);
            if (!await modelCalls.TryCountAsync(assignment.Scope.Workspace, ModelCaller.LiveSections, cancellationToken))
                return new SectionDraft(hold, 0, false) { WaitForAi = DailyLimitMessage };

            var (patch, context, tokens) = await AskAsync(assignment, held, model, cancellationToken);
            var validated = validator.Validate(patch, context);
            var edits = validated.Changed ? Plan(assignment, validated) : [];
            var draft = new SectionDraft(hold, tokens ?? expected, held.Any(r => r.Quotes.Count > 0))
            {
                Summary = validated.Summary,
                Edits = edits,
                Nothing = edits.Count > 0 ? null
                    // Every edit dropped is no patch: the listed entries stay Pending, with no follow-up.
                    : validated.Changed ? "The model's edits were all dropped."
                    : validated.Edits.Any(e => e.Reasons.Contains(EditReason.AlreadyRejected))
                        ? "The change it found was rejected before, and the source still says the same."
                    : "The sources don't call for a change."
            };
            if (!validated.Changed)
                draft.Charge();
            return draft;
        }
        catch
        {
            await hold.DisposeAsync();
            throw;
        }
    }

    /// <returns>The patch, and what the model calls cost: null when the provider didn't say.</returns>
    private async Task<(BlockPatch Patch, SectionRunContext Context, long? Tokens)> AskAsync(
        SectionAssignment assignment, IReadOnlyList<RejectedEdit> held, AiModel model, CancellationToken cancellationToken)
    {
        var (section, document, run) = (assignment.Section, assignment.Document, assignment.Run);
        long digests = 0;
        try
        {
            var sources = new List<SourcePromptItem>();
            // Retrieval (C43.4): a long source gives the passages closest to what the section is about.
            var lookFor = Retrieval.RetrievalQuery.ForSection(section.Title, section.Instruction, assignment.Blocks.Select(b => b.Text));
            foreach (var source in assignment.Inputs.Sources)
            {
                var item = await digest.PrepareAsync(
                    source.Prompt with { RetrievalQuery = lookFor, RetrievalUserId = assignment.Scope.AttributedTo.Id }, _sourceTokenBudget,
                    cancellationToken);
                sources.Add(item);
                Record(run, item.Usage);
                digests += models.Default.Weigh(item.Usage) ?? 0;
            }
            var context = new SectionRunContext(
                document.Title, document.Brief, assignment.Projection.Outline.Select(o => new OutlineItem(o.Block, o.Level, o.Text)).ToList(),
                section.Id, section.Title, section.Instruction, assignment.Mode, assignment.Blocks, sources,
                assignment.Inputs.Upstream.Select(u => u.Prompt).ToList())
            {
                NewItems = assignment.Entries.Count == 0 ? null
                    : assignment.Entries.Select(i => new NewItemPrompt(i.ItemKey, i.Title, i.Url, i.PublishedAt)).ToList(),
                Rejected = held,
                AddPosition = section.AddPosition == AddPosition.Bottom ? ItemPosition.Bottom : ItemPosition.Top,
                FirstFill = assignment.FirstFill
            };
            run.RecordModel(model.Id);
            var answer = await ai.AskAsync(prompts.Build(context) with { Model = model, Repair = true }, cancellationToken);
            Record(run, answer.Usage);
            return (BlockPatch.FromJson(answer.Json), context, model.Weigh(answer.Usage) + digests);
        }
        catch (AiAnswerException ex)
        {
            Record(run, ex.Usage);
            throw;
        }
    }

    /// <summary>What the provider counted, for the run's history: a failed run isn't charged for it.</summary>
    private static void Record(SectionRun run, AiUsage? usage) => run.AddTokens(usage?.Input ?? 0, usage?.Output ?? 0);

    /// <summary>
    /// The C8 table: Ok edits apply directly in automatic mode unless the patch deletes too much; the rest are suggestions
    /// (Flagged ones with their warnings); Dropped ones are left out. The validator leaves placeholder paragraphs out of
    /// the deletion share.
    /// </summary>
    private static List<PlannedEdit> Plan(SectionAssignment assignment, ValidatedPatch patch)
    {
        var automatic = assignment.Section.Changes == ChangesMode.ApplyAutomatically && !assignment.SuggestOnly;
        // A large deletion that would have applied is suggested with each edit flagged LargeDeletion, as when the collab
        // service's measure finds one (SectionPatchApplier).
        var largeDeletion = automatic && patch.LargeDeletion;
        // First wins, never throws: repeated IDs stop the run earlier, and a lookup must not fail after the model call.
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in assignment.Blocks)
            hashes.TryAdd(block.Id, block.Hash);
        return patch.Edits
            .Where(e => e.Verdict != EditVerdict.Dropped)
            .Select(e => new PlannedEdit(
                new CollabPatchEdit(e.Edit.Op.ToWireName(), e.Edit.Block, e.Edit.Op == PatchOp.Delete ? null : e.Edit.Markdown,
                    e.Edit.Op is PatchOp.Replace or PatchOp.Delete ? hashes.GetValueOrDefault(e.Edit.Block) : null),
                new SuggestionEditDraft(
                    e.Edit.Block, e.Edit.Op.ToWireName(), e.Edit.Markdown,
                    e.Verdict == EditVerdict.Ok && !largeDeletion ? SuggestionEditVerdict.Ok : SuggestionEditVerdict.Flagged,
                    largeDeletion ? [.. e.Reasons, EditReason.LargeDeletion] : e.Reasons,
                    e.Citations.Select(c => new SuggestionCitation(
                        c.SourceId, c.SnapshotId, c.SectionId, c.Name ?? c.Key, c.Quote, c.Url, c.FetchedAt, c.Verified, c.InText, c.Disagrees)).ToList()),
                automatic && !largeDeletion && e.Verdict == EditVerdict.Ok))
            .ToList();
    }

    /// <summary>
    /// What the run's model calls may read, in characters: each source whole when it fits the budget, else what the
    /// digest reads plus the budget it is cut to; the section's blocks, its upstream sections and the instructions.
    /// </summary>
    private long EstimatePromptChars(LiveSection section, IReadOnlyList<SectionBlock> blocks, GatheredInputs gathered)
    {
        var budgetChars = (long)_sourceTokenBudget * SourceDigest.CharsPerToken;
        var total = 4_000 + (section.Instruction?.Length ?? 0) + blocks.Sum(b => (long)b.Markdown.Length) +
                     gathered.Upstream.Sum(u => (long)u.Prompt.Markdown.Length);
        foreach (var source in gathered.Sources)
        {
            var length = (long)source.Prompt.Text.Length + (source.Prompt.Diff?.Length ?? 0);
            total += length <= budgetChars ? length : Math.Min(length, SourceDigest.MaxSummaryInputChars) + budgetChars;
        }
        return total;
    }
}
