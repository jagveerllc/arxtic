using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// Runs a live section (CONTRACTS C11) for a <see cref="JobKind.RunSection"/> job:
/// <list type="number">
/// <item>Records the run, takes the section's pending change and shows it Running.</item>
/// <item>A run that needs the model asks whether it may (<see cref="SectionWriter.AuthorizeAsync"/>): the workspace's
/// <c>ai</c> feature, who is charged, the daily cap and the rate limit.</item>
/// <item>Reads the section's blocks from the collab service's live projection, and its inputs
/// (<see cref="SectionInputGatherer"/>). The same inputs as last time finish as NoChange with no model call.</item>
/// <item>Watch marks the section stale; Add new items writes its new entries (<see cref="SectionEntries"/>; the built-in
/// format without an instruction); everything else asks the model for a block patch (<see cref="SectionWriter"/>).</item>
/// <item>Applies the edits as CONTRACTS C8 says (<see cref="SectionPatchApplier"/>), commits the tokens, updates the
/// section's state, marks dependent sections when content changed directly, and notifies.</item>
/// </list>
/// A failure gives the pending change back while the job will retry; the last attempt leaves the section Failing. A run
/// whose edits all met other authors' pending suggestions ends Skipped and holds its change until they're resolved
/// (<see cref="PeopleSuggestionWaits"/>, CONTRACTS C20.5).
/// </summary>
public sealed class SectionRunner(
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    ISectionRunRepository runs,
    IUpdateJobRepository jobs,
    IDocumentRepository documents,
    ICollabClient collab,
    SectionInputGatherer inputs,
    SectionPatchApplier applier,
    PeopleSuggestionWaits waits,
    SectionChanges changes,
    SectionNotifier notifier,
    SuggestionResolver resolver,
    SectionEntries entries,
    SectionWriter writer,
    IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<SectionRunner> logger)
{
    /// <summary>How long a run waits for the node of a section the editor inserts itself.</summary>
    public static readonly TimeSpan PlacementWait = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan PlacementRetry = TimeSpan.FromSeconds(15);

    /// <summary>How many runs back a Watch section looks for what it read when it was up to date.</summary>
    private const int WatchedRuns = 100;

    public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        var section = await sections.GetByIdAsync(job.TargetId, cancellationToken);
        if (section is null)
        {
            logger.LogInformation("Live section {SectionId} of job {JobId} no longer exists", job.TargetId, job.Id);
            return;
        }
        var document = await documents.GetByIdAsync(section.DocumentId, cancellationToken);
        var run = new SectionRun(section.Id, job.Id, job.Trigger, Now());
        await runs.AddAsync(run, cancellationToken);
        await runs.SaveChangesAsync(cancellationToken);
        var state = new Run(job, section, document!, run);

        var skip = document is null || document.IsTrashed ? "The document is in the trash."
            : section.Status == LiveSectionStatus.Detached ? "The section is no longer in its document."
            : null;
        if (skip is not null)
        {
            await FinishAsync(state, Outcome.Skip(skip), cancellationToken);
            return;
        }

        // Taking the pending change is a conditional update: a check that marks the section at the same moment
        // makes this take its newer version.
        var started = Now();
        await SectionWrites.SaveAsync(sections, [section], s =>
        {
            state.Pending = s.TakePendingInputs();
            s.StartRun(started);
        }, cancellationToken);
        try
        {
            await FinishAsync(state, await ExecuteAsync(state, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is JobPostponedException ||
            (ex is OperationCanceledException && cancellationToken.IsCancellationRequested && run.Status == SectionRunStatus.Running))
        {
            // Nothing happened: the run leaves no trace, and the change waits for the postponed job.
            await SectionWrites.SaveAsync(sections, [section], s =>
            {
                s.RestorePendingInputs(state.Pending);
                s.AbandonRun();
            }, CancellationToken.None);
            runs.Remove(run);
            await runs.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // Already completed. Shutdown is not a failed section update.
        }
        catch (Exception ex)
        {
            var final = IsPermanent(ex) || job.AttemptCount >= job.MaxAttempts;
            var message = Describe(ex);
            logger.LogWarning(ex, "Run {RunId} of live section {SectionId} failed ({Final}): {Message}",
                run.Id, section.Id, final ? "final" : "will retry", message);
            var now = Now();
            if (run.Status == SectionRunStatus.Running)
                run.Complete(SectionRunStatus.Failed, now, message);
            await SectionWrites.SaveAsync(sections, [section], s =>
            {
                if (state.Placed)
                    s.MarkFirstPlaced(now);
                s.FailRun(message, final, now);
                if (!final)
                    s.RestorePendingInputs(state.Pending);
            }, CancellationToken.None);
            await runs.SaveChangesAsync(CancellationToken.None);
            if (final)
                await notifier.FailingAsync(section, document!, message, CancellationToken.None);
            throw;
        }
    }

    private async Task<Outcome> ExecuteAsync(Run state, CancellationToken cancellationToken)
    {
        var (job, section, document, run) = state;
        // Suggest an update on a Watch section: one Keep current pass, as a suggestion whatever its changes setting.
        var suggestUpdate = section.Mode == LiveSectionMode.Watch && job.Trigger == TriggerType.Manual;
        state.SuggestOnly = suggestUpdate;

        if (SectionRunPolicy.NeedsModel(section, job.Trigger))
        {
            var access = await writer.AuthorizeAsync(section, job.RequestedByUserId, cancellationToken);
            if (access.Refusal is { } refusal)
                return access.Later ? Outcome.WaitForAi(refusal) : Outcome.Skip(refusal);
            state.Scope = access.Scope;
        }

        await PhaseAsync(job, JobPhases.CheckingSources, cancellationToken);
        var projection = await collab.GetProjectionAsync(document.Id, cancellationToken);
        if (projection.Section(section.Id) is null)
        {
            if (section.PlacedAt is null && Now() - section.CreatedAt < PlacementWait)
                throw new JobPostponedException(PlacementRetry, "The editor hasn't inserted the section yet.");
            return Outcome.Skip("The section isn't in the document.");
        }
        // Saved with the run's outcome: the section stays unchanged in memory meanwhile, so the run's other saves
        // never meet a newer version of it.
        state.Placed = true;
        if (projection.DuplicateSectionIds.Contains(section.Id))
            return Outcome.Skip("The section appears twice in the document; remove the copy.");
        // The projection is the accepted view: blocks a pending suggestion inserts aren't among them.
        var blocks = projection.BlocksOf(section.Id)
            .Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash))
            .ToList();
        if (blocks.Count == 0)
            return Outcome.Skip("The section has no blocks to update.");
        // Blocks sharing an ID (a client wrote them; the collab service repairs them on its next store) can't be told
        // apart by an edit: a run that would edit waits for the repair, before any model call, keeping its change.
        if (!(section.Mode == LiveSectionMode.Watch && !suggestUpdate) &&
            blocks.Select(b => b.Id).Distinct(StringComparer.Ordinal).Count() < blocks.Count)
            return new Outcome(SectionRunStatus.Skipped, "The document is being repaired (some of its blocks share an ID); the section updates after that.",
                null, Changed: false, KeepPending: true);

        // A direct patch an earlier run sent without recording it (it stopped mid-way) is settled from what the
        // document shows first, so its entries aren't written again (CONTRACTS C11).
        foreach (var unrecorded in (await suggestions.ListPendingBySectionAsync(section.Id, cancellationToken)).Where(s => s.Direct))
        {
            try
            {
                await resolver.SettleWithoutMarksAsync(unrecorded, Now(), cancellationToken);
            }
            catch (SuggestionResolvedException)
            {
                // Settled by someone else meanwhile.
            }
        }

        var gathered = await inputs.GatherAsync(section, projection, job.Trigger, cancellationToken);
        state.Inputs = gathered;
        if (gathered.IsEmpty)
            return Outcome.NoChange("The section's inputs have no content yet.", null);
        // Reading only upstream sections that still hold their placeholders (a new template's), a run that would
        // ask the model waits for their content, without a model call; a Watch section records its baseline.
        if (gathered.Sources.Count == 0 && gathered.Upstream.All(u => u.Placeholder) &&
            (section.Mode != LiveSectionMode.Watch || suggestUpdate))
            return Outcome.NoChange("Its upstream sections have no content yet.", null);
        run.RecordInputs(gathered.Json, gathered.Hash);
        if (!suggestUpdate && gathered.Hash == section.LastInputsHash)
            return Outcome.NoChange("The inputs haven't changed.", gathered.Hash);

        if (section.Mode == LiveSectionMode.Watch && !suggestUpdate)
            return await WatchAsync(state, gathered, cancellationToken);
        if (section.Mode == LiveSectionMode.AddItems)
            return await AddItemsAsync(state, projection, blocks, gathered, cancellationToken);
        return await ModelAsync(state, projection, blocks, gathered, SectionMode.KeepCurrent, [], cancellationToken);
    }

    /// <summary>
    /// Watch never edits: changed inputs make the section stale. Its first run only notes what it read, and so does a
    /// run for a settings change (new inputs or instruction aren't news about the content), unless content changed too.
    /// </summary>
    private async Task<Outcome> WatchAsync(Run state, GatheredInputs gathered, CancellationToken cancellationToken)
    {
        if (state.Section.LastInputsHash is null)
            return Outcome.NoChange("Watching these inputs from now on.", gathered.Hash);
        if (state.Job.Trigger == TriggerType.SettingsChange && state.Pending is null or { Reason: TriggerType.SettingsChange })
            return Outcome.NoChange("Watching the new inputs from now on.", gathered.Hash);

        var changed = gathered.ChangedSince(await UpToDateInputsAsync(state.Section, cancellationToken));
        var reason = $"{(changed.Count == 0 ? "The inputs" : string.Join(", ", changed))} changed since this section was last brought up to date.";
        await notifier.StaleAsync(state.Section, state.Document, reason, cancellationToken);
        return new Outcome(SectionRunStatus.Succeeded, null, gathered.Hash, Changed: false, StaleReason: reason);
    }

    /// <summary>
    /// What a Watch section read when someone last brought it up to date. Runs that marked it stale since then don't
    /// count: what they named is still news.
    /// </summary>
    private async Task<string?> UpToDateInputsAsync(LiveSection section, CancellationToken cancellationToken)
    {
        var broughtUpToDate = section.KeptAt > section.LastChangedAt ? section.KeptAt : section.LastChangedAt ?? section.KeptAt;
        return (await runs.ListBySectionAsync(section.Id, WatchedRuns, cancellationToken)).Reverse()
            .Where(r => r.InputsJson is not null && r.Status is SectionRunStatus.NoChange or SectionRunStatus.Succeeded)
            .TakeWhile(r => r.Status == SectionRunStatus.NoChange || r.StartedAt <= broughtUpToDate)
            .LastOrDefault()?.InputsJson;
    }

    /// <summary>
    /// Add new items (CONTRACTS C11): the entries <see cref="SectionEntries"/> chose. Without an instruction the built-in
    /// format writes them; with one the model is told exactly which entries to add, and where.
    /// </summary>
    private async Task<Outcome> AddItemsAsync(
        Run state, Projection projection, IReadOnlyList<SectionBlock> blocks, GatheredInputs gathered, CancellationToken cancellationToken)
    {
        var section = state.Section;
        var placeholder = BuiltInEntries.IsPlaceholder(blocks, section.Title);
        var firstFill = state.Job.Trigger == TriggerType.FirstFill || placeholder;
        var instructed = !string.IsNullOrWhiteSpace(section.Instruction);
        var chosen = await entries.ChooseAsync(section, gathered, firstFill, cancellationToken);
        state.Entries = chosen;

        if (chosen.Fresh == 0)
        {
            // Nothing new: the section's pending suggestion stays as it is.
            return firstFill && placeholder && instructed
                ? await ModelAsync(state, projection, blocks, gathered, SectionMode.KeepCurrent, [], cancellationToken, firstFill: true)
                : Outcome.NoChange("There are no new items.", gathered.Hash);
        }

        // A first fill is asked for as Keep current, and checked as a first fill: placeholders and the title heading (C8).
        if (instructed)
            return await ModelAsync(state, projection, blocks, gathered, placeholder ? SectionMode.KeepCurrent : SectionMode.AddItems, chosen.Items,
                cancellationToken, firstFill: placeholder);

        var items = chosen.Items;
        var summary = items.Count == 1 ? $"Added \"{items[0].Title ?? items[0].ItemKey}\"." : $"Added {items.Count} new items.";
        return await ApplyAsync(state, projection, summary, [SectionEntries.Edit(section, blocks, gathered, items)], cancellationToken, items);
    }

    /// <summary>Asks the model for a block patch (<see cref="SectionWriter"/>) and applies what survives its checks.</summary>
    private async Task<Outcome> ModelAsync(
        Run state, Projection projection, IReadOnlyList<SectionBlock> blocks, GatheredInputs gathered, SectionMode mode,
        IReadOnlyList<LiveSectionItem> items, CancellationToken cancellationToken, bool firstFill = false)
    {
        var (job, section, document, run) = state;
        await PhaseAsync(job, JobPhases.CallingLlm, cancellationToken);
        await using var draft = await writer.WriteAsync(
            new SectionAssignment(section, document, run, job.RequestedByUserId, state.Scope!, projection, blocks, gathered, mode, items, firstFill, state.SuggestOnly),
            cancellationToken);
        if (draft.WaitForAi is { } reason)
            return Outcome.WaitForAi(reason);
        state.StillRejected = draft.StillRejected;
        if (draft.Nothing is { } nothing)
            return Outcome.NoChange(nothing, gathered.Hash);
        // A patch that goes in writes every entry the model was told to add (C11): no text matching.
        var outcome = await ApplyAsync(state, projection, draft.Summary, draft.Edits, cancellationToken, items);
        if (outcome.Status is SectionRunStatus.Succeeded or SectionRunStatus.NoChange)
            draft.Charge();
        return outcome;
    }

    private async Task<Outcome> ApplyAsync(
        Run state, Projection projection, string summary, IReadOnlyList<PlannedEdit> planned, CancellationToken cancellationToken,
        IReadOnlyList<LiveSectionItem>? items = null)
    {
        var (job, section, document, _) = state;
        await PhaseAsync(job, JobPhases.Applying, cancellationToken);
        var applied = await applier.ApplyAsync(section, document, state.RunRow.Id, summary, projection, planned, cancellationToken, items);

        if (applied.ConflictsOnly)
        {
            // Every edit met a block someone else's pending suggestion holds: people's words win. The run waits for
            // them without failing, and runs again once they are resolved (C20.5 rule 3).
            if (await WaitingForAsync(section, applied, cancellationToken) is { Count: > 0 } blockers)
            {
                logger.LogInformation("Run {RunId} of live section {SectionId} waits for {Count} suggestions of other authors",
                    state.RunRow.Id, section.Id, blockers.Count);
                return Outcome.WaitForPeople(PeopleSuggestionWaits.Message(blockers.Count));
            }
            // People changed the blocks while the model wrote: read them again, once.
            if (job.AttemptCount <= 1)
                throw new SectionChangedException();
            return new Outcome(SectionRunStatus.Failed, "The section changed while it was updated, twice; its edits weren't applied.",
                null, Changed: false);
        }

        if (applied.Applied is { } direct)
        {
            await changes.UpstreamChangedAsync(section.Id, cancellationToken, state.Pending?.Depth ?? 0);
            await notifier.UpdatedAsync(section, document, direct.Summary, cancellationToken);
        }
        if (applied.Pending is { } waiting)
            await notifier.ChangesWaitingAsync(section, document, waiting.Summary, cancellationToken, waiting.Id);

        // Entries still waiting (past the cap): a follow-up runs while each run brings the waiting count down, and
        // only when it wrote newly waiting entries (C11). Every patch writes all its entries, so the
        // chain ends. (The inputs hash isn't saved while entries wait: see FinishAsync.)
        var inputsHash = state.Inputs?.Hash;
        var followUp = false;
        if (state.Entries is { Fresh: > 0 } chosen)
        {
            var left = await entries.WaitingAsync(section, cancellationToken);
            followUp = left > 0 && left < chosen.WaitingBefore;
        }

        return new Outcome(applied.Primary is null ? SectionRunStatus.NoChange : SectionRunStatus.Succeeded,
            applied.Primary is null ? "Nothing could be applied." : null, inputsHash,
            Changed: applied.Applied is not null, SuggestionId: applied.Primary?.Id, FollowUp: followUp);
    }

    /// <summary>
    /// The pending suggestions of other authors that held the blocks of every edit, when every conflict was
    /// <c>pending-suggestion</c> on such a block (C20.5 rule 3); otherwise none.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> WaitingForAsync(LiveSection section, AppliedPatch applied, CancellationToken cancellationToken)
    {
        if (applied.Latest is not { } latest || applied.Conflicts.Count == 0 ||
            applied.Conflicts.Any(c => c.Reason != CollabConflictReasons.PendingSuggestion))
            return [];
        var blockers = new HashSet<Guid>();
        foreach (var block in applied.Conflicts.Select(c => c.Block).Distinct(StringComparer.Ordinal))
        {
            var held = await waits.BlockersAsync(section.Id, latest, [block], cancellationToken);
            if (held.Count == 0)
                return [];
            blockers.UnionWith(held);
        }
        return blockers.ToList();
    }

    private async Task FinishAsync(Run state, Outcome outcome, CancellationToken cancellationToken)
    {
        var (job, section, _, run) = state;
        var now = Now();
        run.Complete(outcome.Status, now, outcome.Message);
        if (outcome.SuggestionId is { } suggestionId)
            run.AttachSuggestion(suggestionId);

        // The next run's diffs start from what this one read.
        if (outcome.Status is SectionRunStatus.Succeeded or SectionRunStatus.NoChange && outcome.InputsHash is not null && state.Inputs is { } gathered)
        {
            foreach (var source in gathered.Sources)
                source.Input.RecordSnapshotUsed(source.Snapshot.Id);
        }
        // While Add new items entries wait, the inputs hash is never saved, whatever the outcome (C11): the
        // run after an accept, and Update now, can always write them.
        var inputsHash = outcome.InputsHash;
        if (inputsHash is not null && section.Mode == LiveSectionMode.AddItems && await entries.WaitingAsync(section, cancellationToken) > 0)
            inputsHash = null;
        // Checks and people change the section during a run: the outcome is applied to its newest version, with the
        // pending count read again on each try.
        await SectionWrites.SaveAsync(sections, [section], async s =>
        {
            if (state.Placed)
                s.MarkFirstPlaced(now);
            if (state.StillRejected == false)
                s.ClearKept();
            if (outcome.Status == SectionRunStatus.Failed)
                s.FailRun(outcome.Message ?? "The run failed.", final: true, now);
            else if (outcome.StaleReason is { } reason && outcome.InputsHash is { } hash)
                s.MarkStale(reason, hash, now);
            else if (s.RunStartedAt is not null)
                s.CompleteRun(outcome.Status == SectionRunStatus.Skipped ? null : inputsHash, outcome.Changed, now);
            if (outcome.FollowUp)
                s.MarkInputsChanged(TriggerType.SourceChange, now, TimeSpan.Zero);
            if (outcome.KeepPending)
            {
                // The change it ran for waits for AI, with its requester; a first fill becomes one.
                if (state.Pending is { } pending)
                    s.RestorePendingInputs(pending);
                else
                    s.MarkInputsChanged(job.Trigger, now, options.Value.Debounce, job.RequestedByUserId);
            }
            if (outcome.HoldPending)
            {
                // The change it ran for waits for people's suggestions: kept, but not due until they're resolved.
                s.HoldPendingInputs(state.Pending ?? new PendingInputs(now, job.Trigger, job.RequestedByUserId, null, 0));
            }
            s.SetPendingSuggestions(await suggestions.CountPendingBySectionAsync(s.Id, cancellationToken));
        }, cancellationToken);

        job.SetPhase(outcome.Status switch
        {
            SectionRunStatus.NoChange => JobPhases.NoChange,
            SectionRunStatus.Skipped => JobPhases.Skipped,
            SectionRunStatus.Failed => JobPhases.Failed,
            _ => job.Phase ?? JobPhases.Applying
        });
        await runs.SaveChangesAsync(cancellationToken);
        await jobs.SaveChangesAsync(cancellationToken);
        await notifier.SettleAsync(section, cancellationToken);
        if (outcome.Status == SectionRunStatus.Failed && state.Document is { } document)
            await notifier.FailingAsync(section, document, outcome.Message ?? "The run failed.", cancellationToken);
        logger.LogInformation("Run {RunId} of live section {SectionId}: {Status} {Message}", run.Id, section.Id, outcome.Status, outcome.Message);
    }

    private async Task PhaseAsync(UpdateJob job, string phase, CancellationToken cancellationToken)
    {
        job.SetPhase(phase);
        await jobs.SaveChangesAsync(cancellationToken);
    }

    /// <summary>402 and 403 problems (no ai feature, no budget) and a rejected usage request don't change on retry.</summary>
    private static bool IsPermanent(Exception ex) =>
        ex is ProblemException { Status: 402 or 403 } or UsageRejectedException or FeatureDisabledException;

    /// <summary>A message for the run's history and the section header: what failed, without internals.</summary>
    internal static string Describe(Exception ex) => ex switch
    {
        SectionChangedException changed => changed.Message,
        ProblemException problem => problem.Message,
        AiAnswerException { InnerException: null } => "The model's answer wasn't a valid patch.",
        AiAnswerException or HttpRequestException or TimeoutException => "The AI provider couldn't be reached or returned an error.",
        CollabRequestException => "The collab service refused the change.",
        OperationCanceledException => "The run was interrupted.",
        FormatException => "The model's answer wasn't a valid patch.",
        _ => "The run failed."
    };

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    /// <summary>What a run is working on, and what it has found so far.</summary>
    private sealed class Run(UpdateJob job, LiveSection section, Document document, SectionRun run)
    {
        public UpdateJob Job { get; } = job;
        public LiveSection Section { get; } = section;
        public Document Document { get; } = document;
        public SectionRun RunRow { get; } = run;
        public GenerationScope? Scope { get; set; }
        public GatheredInputs? Inputs { get; set; }

        /// <summary>The change this run took from the section (given back if it fails and retries).</summary>
        public PendingInputs? Pending { get; set; }

        /// <summary>The run found the section's node in the document.</summary>
        public bool Placed { get; set; }

        /// <summary>Whether its inputs still say something people rejected; null for a run that didn't get to look.</summary>
        public bool? StillRejected { get; set; }

        /// <summary>Every edit becomes a suggestion (Suggest an update on a Watch section).</summary>
        public bool SuggestOnly { get; set; }

        /// <summary>Add new items: what the run chose to write.</summary>
        public ChosenEntries? Entries { get; set; }

        public void Deconstruct(out UpdateJob job, out LiveSection section, out Document document, out SectionRun run)
        {
            job = Job;
            section = Section;
            document = Document;
            run = RunRow;
        }
    }

    private sealed record Outcome(
        SectionRunStatus Status, string? Message, string? InputsHash, bool Changed, string? StaleReason = null, Guid? SuggestionId = null,
        bool FollowUp = false, bool KeepPending = false, bool HoldPending = false)
    {
        public static Outcome Skip(string message) => new(SectionRunStatus.Skipped, message, null, Changed: false);

        /// <summary>
        /// Skipped while people's suggestions hold the blocks it would change (C20.5): never Failing, the inputs hash
        /// unsaved, its change held until they're resolved.
        /// </summary>
        public static Outcome WaitForPeople(string message) => new(SectionRunStatus.Skipped, message, null, Changed: false, HoldPending: true);

        /// <summary>
        /// Skipped until the model can be called (AI is available, the workspace is under its daily cap): the section
        /// keeps its pending change.
        /// </summary>
        public static Outcome WaitForAi(string message) => new(SectionRunStatus.Skipped, message, null, Changed: false, KeepPending: true);

        public static Outcome NoChange(string message, string? inputsHash) => new(SectionRunStatus.NoChange, message, inputsHash, Changed: false);
    }
}

/// <summary>Every edit of a run met a block people changed meanwhile; the job runs again once, reading them anew.</summary>
public sealed class SectionChangedException()
    : Exception("The section changed while it was updated; trying again with its new content.");
