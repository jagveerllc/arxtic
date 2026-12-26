using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Sources;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Tools;

/// <summary>An edit as an agent or the assistant writes it (C8's edit, with the <c>baseHash</c> it read).</summary>
/// <param name="BaseHash">The block's <c>hash</c> from <c>read_document</c>: required for replace and delete.</param>
/// <param name="Citations">By source ID (<see cref="PatchCitation.Source"/> the ID), live section ID, or web address (<see cref="PatchCitation.OfUrl"/>).</param>
public sealed record ProposedEdit(PatchOp Op, string Block, string? Markdown, string? BaseHash, IReadOnlyList<PatchCitation> Citations);

/// <summary>
/// What to propose: edits to one document, in a live section (<see cref="SectionId"/>) or in document scope (null:
/// the top-level blocks outside live sections, where inserting next to a section's node is allowed), or to a selection
/// (<see cref="Blocks"/>, the assistant's refine: all inside one section, or all outside).
/// </summary>
/// <param name="Unasked">
/// Nobody asked for it (a weekly check, C12.3): it is under no person's name, and what people rejected before is dropped
/// while the sources still say it.
/// </param>
public sealed record EditProposal(
    Guid DocumentId, Guid? SectionId, string Summary, IReadOnlyList<ProposedEdit> Edits, IReadOnlyList<string>? Blocks = null,
    bool Unasked = false);

/// <summary>An edit by its index in the proposal, and why it was dropped, flagged or not applied.</summary>
public sealed record ProposalDropped(int Edit, string Reason);

public sealed record ProposalFlagged(int Edit, IReadOnlyList<string> Reasons);

public sealed record ProposalConflict(int Edit, string Reason);

/// <summary>
/// What became of a proposal (C26.2): the suggestion that holds it (null when nothing reached the document), the edits
/// that went in (as a suggestion, or directly), those the collab service refused (<c>pending-suggestion</c>,
/// <c>hash-mismatch</c>...), those the validator dropped or flagged, the versions around a direct change, and whether a
/// direct proposal was suggested instead (a flagged edit, or a large deletion).
/// </summary>
public sealed record ProposalResult(
    Guid? SuggestionId,
    IReadOnlyList<int> Applied,
    IReadOnlyList<ProposalConflict> Conflicts,
    IReadOnlyList<ProposalDropped> Dropped,
    IReadOnlyList<ProposalFlagged> Flagged,
    CollabVersionPair? Versions,
    bool Direct,
    bool SuggestedInstead);

/// <summary>
/// Turns an agent's or the assistant's edits into a suggestion, or (agents with <c>apply</c>) a direct change, as C26.3
/// says. Shared by <c>propose_edits</c>, <c>apply_edits</c>, <c>create_document</c> and the assistant.
/// <list type="number">
/// <item><b>Access.</b> The person must be able to edit the document now (Edit level, not in the trash), from the
/// workspace's routes; a section must be the document's and not detached.</item>
/// <item><b>Validation.</b> The patch validator in the author's mode (C25.5): edits outside the scope, on a live
/// section's node, empty or past the cap are dropped; unverified citations, unsupported figures and links, and hidden
/// characters are flagged. Citations name a source of the workspace by ID (checked against its latest successful
/// snapshot), a live section of the workspace by ID (against its Markdown), or a web address (shown
/// unverified).</item>
/// <item><b>Recording.</b> The suggestion is stored first (author Agent or Assistant, the person as
/// <c>AuthorUserId</c>, <see cref="ToolCaller.AuthorName"/> as its name), then sent with its base hashes and no
/// supersede: another pending suggestion on a block is a <c>pending-suggestion</c> conflict, reported. A 503 is sent
/// again under the same ID, and <c>already-applied</c> then counts as applied. A patch whose answer never came (the
/// collab service still unavailable after the last try, or the caller gone: the assistant's Stop or deadline, an MCP
/// client that disconnected) may still have gone in, so what it did is read from the document before the error goes on:
/// the stored suggestion then holds its blocks, or is removed, and is never left pending with none.</item>
/// <item><b>Direct</b> (<see cref="ProposeAsync"/> with <c>direct</c>): only when every kept edit is Ok and the patch
/// isn't a large deletion. It carries <c>LiveSections:AutoDeleteThreshold</c> as <c>maxDeletionShare</c>, measured over
/// the scope, tightened by the scope's deletion ledger (the section's, or the document's outside live sections), which
/// the change then adds to (C25.3: an agent's direct change counts toward the cumulative deletion since a person's last
/// review). A collab
/// <c>large-deletion</c> refusal sends the same suggestion again as one, flagged <c>LargeDeletion</c> or
/// <c>CumulativeDeletion</c>. Versions are BeforeAi and AfterAi with the suggestion's ID.</item>
/// </list>
/// A suggestion in a live section makes the section's runs wait for it (C20.5) and shows as its changes waiting. An
/// agent's suggestion is notified as <c>ChangesWaiting</c> as a section run's is (<see cref="NotifyAsync"/>); the
/// assistant's never are, since they answer the person's own request in the editor.
/// </summary>
public sealed class EditProposer(
    IDocumentAccessResolver resolver,
    IDocumentRepository documents,
    ICollabClient collab,
    IPatchValidator validator,
    ISuggestionRepository suggestions,
    ILiveSectionRepository sections,
    ISourceRepository sources,
    ISourceSnapshotRepository snapshots,
    IProjectRepository projects,
    DeletionLedger ledger,
    SectionChanges changes,
    SectionNotifier notifier,
    PersonSuggestions people,
    RejectedChanges rejected,
    TimeProvider time,
    ILogger<EditProposer> logger)
{
    /// <summary>Tries of one patch while the collab service is unavailable.</summary>
    public const int PatchTries = 3;

    /// <summary>The wait before a retry, times the attempt; tests set it to zero.</summary>
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Sources or sections one proposal may cite.</summary>
    public const int MaxCited = 20;

    /// <exception cref="ToolException">Invalid edits (<c>invalid-input</c>), a section that isn't the document's.</exception>
    /// <exception cref="RuleException">404. The document or section isn't the caller's to see.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller can't edit the document.</exception>
    public async Task<ProposalResult> ProposeAsync(
        ToolCaller caller, PatchAuthor author, EditProposal proposal, bool direct, CancellationToken cancellationToken)
    {
        if (author == PatchAuthor.SectionRun)
            throw new RuleException(400, "Section runs send their own patches.");
        if (direct && author == PatchAuthor.Assistant)
            throw new RuleException(400, "The assistant's edits are always suggestions (C28.3).");
        RequireValid(proposal);

        var docCaller = await DocumentAccess.RequireAsync(
            resolver, caller.Sub, caller.WorkspaceSlug, proposal.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        if (!docCaller.CanEdit || docCaller.Workspace.Id != caller.WorkspaceId)
            throw new RuleException(403, "You can't change this document.");
        var document = docCaller.Document;
        LiveSectionAccess.RequireEditable(document);

        Projection projection;
        try
        {
            projection = await collab.GetProjectionAsync(document.Id, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
        var (scope, collabSection) = await ScopeAsync(proposal, document, projection, cancellationToken);

        var patch = new BlockPatch(true, proposal.Summary, proposal.Edits.Select(e => new PatchEdit(e.Op, e.Block, e.Markdown, e.Citations)).ToList());
        var context = AuthoredPatchContext.For(projection, scope, document.Title,
            await SourcesAsync(caller, proposal, cancellationToken), await SectionsAsync(caller, proposal, document.Id, projection, cancellationToken));
        if (proposal.Unasked)
        {
            var texts = context.Sources.Select(s => (Id: s.SourceId, s.Text)).Concat(context.Upstream.Select(u => (Id: u.SectionId, Text: u.Markdown)))
                .ToDictionary(t => t.Id, t => t.Text);
            context = context with { Rejected = await rejected.InForceAsync(document.Id, proposal.SectionId, context.Blocks, texts, cancellationToken) };
        }
        var validated = validator.Validate(patch, context, author, scope);

        var dropped = new List<ProposalDropped>();
        var flagged = new List<ProposalFlagged>();
        var kept = new List<(int Index, ValidatedEdit Edit)>();
        for (var i = 0; i < validated.Edits.Count; i++)
        {
            var edit = validated.Edits[i];
            if (edit.Verdict == EditVerdict.Dropped)
                dropped.Add(new ProposalDropped(i, edit.Reasons.FirstOrDefault() ?? "Dropped"));
            else
            {
                kept.Add((i, edit));
                if (edit.Verdict == EditVerdict.Flagged)
                    flagged.Add(new ProposalFlagged(i, edit.Reasons));
            }
        }
        if (kept.Count == 0)
            return new ProposalResult(null, [], [], dropped, flagged, null, Direct: false, SuggestedInstead: false);

        // Flagged edits and a large deletion are never applied directly: the whole patch is suggested (C8).
        var suggestedInstead = direct && (flagged.Count > 0 || validated.LargeDeletion);
        var sendDirect = direct && !suggestedInstead;
        var drafts = kept.Select(k => Draft(k.Edit, validated.LargeDeletion ? EditReason.LargeDeletion : null)).ToList();
        if (validated.LargeDeletion)
            flagged = kept.Select(k => new ProposalFlagged(k.Index, [.. k.Edit.Reasons, EditReason.LargeDeletion])).ToList();

        var suggestion = Suggestion.ForAuthor(Guid.NewGuid(), document.WorkspaceId, document.Id, collabSection,
            author == PatchAuthor.Agent ? SuggestionAuthorKind.Agent : SuggestionAuthorKind.Assistant,
            proposal.Unasked ? null : docCaller.User.Id, caller.AuthorName, validated.Summary, drafts, Now());
        if (sendDirect)
            suggestion.MarkDirectPatch();
        await suggestions.AddAsync(suggestion, cancellationToken);
        await suggestions.SaveChangesAsync(cancellationToken);

        var wire = kept.Select(k => new CollabPatchEdit(k.Edit.Edit.Op.ToWireName(), k.Edit.Edit.Block, k.Edit.Edit.Markdown,
            k.Edit.Edit.Op is PatchOp.Replace or PatchOp.Delete ? proposal.Edits[k.Index].BaseHash : null)).ToList();
        DeletionAllowance? allowance = null;
        CollabPatchResult? result = null;
        if (sendDirect)
        {
            // The scope's ledger tightens the threshold by what earlier direct changes removed since a person's review.
            allowance = collabSection is { } sectionId
                ? await ledger.AllowanceAsync(sectionId,
                    projection.BlocksOf(sectionId).Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList(), cancellationToken)
                : await ledger.DocumentAllowanceAsync(document.Id,
                    projection.Blocks.Where(b => b.SectionId is null).Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList(),
                    cancellationToken);
            var share = allowance.Share;
            var sent = allowance;
            result = await SendAsync(document.Id, suggestion,
                new CollabPatchRequest(collabSection, suggestion.Id, CollabPatchMode.Direct, wire, MaxDeletionShare: share), projection,
                found => AfterAsync(docCaller, collabSection, direct: true, sent, found, CancellationToken.None), cancellationToken);
            if (result is null)
            {
                // Removes too much of the scope (with what earlier direct changes removed since a review): suggested instead.
                var reason = allowance.Tightened ? EditReason.CumulativeDeletion : EditReason.LargeDeletion;
                logger.LogInformation("Direct edits {SuggestionId} on document {DocumentId} remove too much ({Reason}); suggesting them instead",
                    suggestion.Id, document.Id, reason);
                suggestion.SuggestInstead([], reason);
                await suggestions.SaveChangesAsync(CancellationToken.None);
                flagged = kept.Select(k => new ProposalFlagged(k.Index, [.. k.Edit.Reasons, reason])).ToList();
                suggestedInstead = true;
                sendDirect = false;
            }
        }
        result ??= await SendAsync(document.Id, suggestion,
            new CollabPatchRequest(collabSection, suggestion.Id, CollabPatchMode.Suggest, wire), projection,
            found => AfterAsync(docCaller, collabSection, direct: false, null, found, CancellationToken.None), cancellationToken);

        var blocks = result!.Projection.Suggestions.FirstOrDefault(s => s.Id == suggestion.Id)?.Blocks ?? [];
        var conflicts = result.Conflicts.GroupBy(c => c.Edit).ToDictionary(g => g.Key, g => g.First().Reason);
        var editBlocks = result.EditBlocks is { } lists
            ? result.Applied.Where(i => i >= 0 && i < lists.Count).ToDictionary(i => i, i => lists[i])
            : null;
        suggestion.RecordPatch(Enumerable.Range(0, kept.Count).ToList(), sendDirect, result.Applied, conflicts, blocks, Now(), editBlocks);
        var applied = result.Applied.Where(i => i >= 0 && i < kept.Count).Select(i => kept[i].Index).ToList();
        if (!suggestion.AnyApplied)
            suggestions.Remove(suggestion);
        // The document has changed: what it did is recorded whatever the caller does now.
        await suggestions.SaveChangesAsync(CancellationToken.None);

        if (applied.Count > 0)
            await AfterAsync(docCaller, collabSection, sendDirect, allowance, result, CancellationToken.None);
        if (author == PatchAuthor.Agent && !sendDirect && suggestion.AnyApplied && suggestion.IsPending)
            await NotifyAsync(document, suggestion, CancellationToken.None);
        logger.LogInformation(
            "{Author} {Mode} on document {DocumentId} for user {UserId}: {Applied} applied, {Conflicts} conflicts, {Dropped} dropped, {Flagged} flagged",
            author, sendDirect ? "direct edits" : "suggestion", document.Id, docCaller.User.Id, applied.Count, conflicts.Count, dropped.Count, flagged.Count);
        return new ProposalResult(
            suggestion.AnyApplied ? suggestion.Id : null,
            applied,
            conflicts.Select(c => new ProposalConflict(kept[c.Key].Index, c.Value)).ToList(),
            dropped,
            flagged,
            sendDirect ? result.Versions : null,
            sendDirect && applied.Count > 0,
            suggestedInstead);
    }

    /// <summary>What a change did to the document and its sections, once something went in.</summary>
    private async Task AfterAsync(
        DocumentCaller caller, Guid? sectionId, bool direct, DeletionAllowance? allowance, CollabPatchResult result, CancellationToken cancellationToken)
    {
        if (direct)
        {
            caller.Document.MarkEdited(caller.User.Id);
            await documents.SaveChangesAsync(cancellationToken);
            // Outside live sections, what it removed counts toward the document's ledger (an agent's change is never a review).
            if (sectionId is null && allowance is not null)
                await ledger.RecordDocumentAsync(caller.Document.Id, allowance, result.Deletion, cancellationToken);
        }
        if (sectionId is not { } id || await sections.GetByIdAsync(id, cancellationToken) is not { } section)
            return;
        if (direct)
        {
            // The section's content changed: what it removed counts toward its ledger, and the sections reading it run.
            if (allowance is not null)
                await ledger.RecordAsync(id, allowance, result.Deletion, personEdited: false, cancellationToken);
            await changes.UpstreamChangedAsync(id, cancellationToken);
        }
        var now = time.GetUtcNow().UtcDateTime;
        await SectionWrites.SaveAsync(sections, [section], async s =>
        {
            if (direct)
                s.RecordChange(now);
            s.SetPendingSuggestions(await suggestions.CountPendingBySectionAsync(s.Id, cancellationToken));
        }, cancellationToken);
        await notifier.SettleAsync(section, cancellationToken);
    }

    /// <summary>
    /// An agent's suggestion waits for review (C23.1), as a section run's does: in a live section, the section's
    /// <c>ChangesWaiting</c> (one unread per section); outside live sections, one unread per suggestion. The token's person
    /// is told too when they are responsible for it: an agent works on its own, as a section run does. A failure is logged;
    /// the suggestion stands.
    /// </summary>
    private async Task NotifyAsync(Document document, Suggestion suggestion, CancellationToken cancellationToken)
    {
        try
        {
            if (suggestion.SectionId is not { } sectionId)
                await people.ChangesWaitingAsync(document, suggestion, cancellationToken);
            else if (await sections.GetByIdAsync(sectionId, cancellationToken) is { } section)
                await notifier.ChangesWaitingAsync(section, document, suggestion, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't notify about agent suggestion {SuggestionId} on document {DocumentId}", suggestion.Id, document.Id);
        }
    }

    /// <summary>The validator's scope and the collab service's section (null for document scope).</summary>
    private async Task<(PatchScope Scope, Guid? Section)> ScopeAsync(
        EditProposal proposal, Document document, Projection projection, CancellationToken cancellationToken)
    {
        if (proposal.Blocks is { } selection)
        {
            var inSelection = projection.Blocks.Where(b => selection.Contains(b.Id, StringComparer.Ordinal)).ToList();
            var owners = inSelection.Select(b => b.SectionId).Distinct().ToList();
            if (inSelection.Count == 0)
                throw new ToolException(ToolErrors.InvalidInput, "None of the selected blocks are in the document now; read it again.");
            if (owners.Count > 1)
                throw new ToolException(ToolErrors.InvalidInput, "A selection is inside one live section or outside all of them, not both.");
            if (owners[0] is { } owner)
                await RequireSectionAsync(owner, document, projection, cancellationToken);
            return (PatchScope.Blocks(selection), owners[0]);
        }
        if (proposal.SectionId is { } sectionId)
        {
            await RequireSectionAsync(sectionId, document, projection, cancellationToken);
            return (PatchScope.Section(sectionId), sectionId);
        }
        return (PatchScope.Document, null);
    }

    private async Task RequireSectionAsync(Guid sectionId, Document document, Projection projection, CancellationToken cancellationToken)
    {
        var section = await sections.GetByIdAsync(sectionId, cancellationToken);
        if (section is null || section.DocumentId != document.Id)
            throw new RuleException(404, "Live section not found.");
        if (section.Status == LiveSectionStatus.Detached || projection.Section(sectionId) is null)
            throw new SectionDetachedException();
    }

    /// <summary>
    /// The workspace's sources the edits cite by ID, each with its latest successful snapshot. One elsewhere, or
    /// without content, isn't given, so its quotes don't verify.
    /// </summary>
    private async Task<IReadOnlyList<SourcePromptItem>> SourcesAsync(ToolCaller caller, EditProposal proposal, CancellationToken cancellationToken)
    {
        var items = new List<SourcePromptItem>();
        foreach (var id in CitedIds(proposal).Take(MaxCited))
        {
            if (await sources.GetByIdAsync(id, cancellationToken) is not { } source
                || await projects.GetByIdAsync(source.ProjectId, cancellationToken) is not { } project || project.WorkspaceId != caller.WorkspaceId
                || await snapshots.GetLatestSucceededAsync(source.Id, cancellationToken) is not { Text: { } text } snapshot)
                continue;
            items.Add(new SourcePromptItem(id.ToString(), source.Id, snapshot.Id, source.Name, source.ConnectorType.ToString(),
                SourceLinks.UrlOf(source), new DateTimeOffset(DateTime.SpecifyKind(snapshot.FetchedAtUtc, DateTimeKind.Utc)),
                snapshot.DiffFromPrevious, text, Summarized: false));
        }
        return items;
    }

    /// <summary>
    /// The workspace's live sections the edits cite by ID, with their Markdown (this document's as it is now). Not those of
    /// another document that is restricted (C16.9).
    /// </summary>
    private async Task<IReadOnlyList<UpstreamPromptItem>> SectionsAsync(
        ToolCaller caller, EditProposal proposal, Guid documentId, Projection projection, CancellationToken cancellationToken)
    {
        var cited = CitedIds(proposal).Take(MaxCited).ToList();
        if (cited.Count == 0)
            return [];
        var items = new List<UpstreamPromptItem>();
        foreach (var section in await sections.ListByIdsAsync(cited, cancellationToken))
        {
            if (section.WorkspaceId != caller.WorkspaceId
                || section.DocumentId != documentId && await documents.GetByIdAsync(section.DocumentId, cancellationToken) is not { Restricted: false })
                continue;
            var view = section.DocumentId == documentId ? projection : await documents.GetProjectionAsync(section.DocumentId, cancellationToken);
            if (view?.Section(section.Id) is null)
                continue;
            items.Add(new UpstreamPromptItem(section.Id.ToString(), section.Id, section.Title,
                string.Join("\n\n", view.BlocksOf(section.Id).Select(b => b.Markdown))));
        }
        return items;
    }

    private static IEnumerable<Guid> CitedIds(EditProposal proposal) =>
        proposal.Edits.SelectMany(e => e.Citations).Where(c => c.Url is null)
            .Select(c => Guid.TryParseExact(c.Source, "D", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct();

    private static SuggestionEditDraft Draft(ValidatedEdit edit, string? alsoFlag)
    {
        var reasons = alsoFlag is null || edit.Reasons.Contains(alsoFlag) ? edit.Reasons : [.. edit.Reasons, alsoFlag];
        return new SuggestionEditDraft(
            edit.Edit.Block,
            edit.Edit.Op.ToWireName(),
            edit.Edit.Markdown,
            edit.Verdict == EditVerdict.Ok && alsoFlag is null ? SuggestionEditVerdict.Ok : SuggestionEditVerdict.Flagged,
            reasons,
            edit.Citations.Select(c => new SuggestionCitation(
                c.SourceId, c.SnapshotId, c.SectionId, c.Name ?? c.Url ?? c.Key, c.Quote, c.Url, c.FetchedAt, c.Verified, c.InText)).ToList());
    }

    /// <summary>The edits' own rules, before anything is read: the caps of C7, and base hashes where they're needed.</summary>
    private static void RequireValid(EditProposal proposal)
    {
        if (proposal.Edits.Count == 0)
            throw new ToolException(ToolErrors.InvalidInput, "input.edits: give at least one edit");
        if (proposal.Edits.Count > CollabPatchRequest.MaxEdits)
            throw new ToolException(ToolErrors.InvalidInput, $"input.edits: at most {CollabPatchRequest.MaxEdits} edits");
        long total = 0;
        for (var i = 0; i < proposal.Edits.Count; i++)
        {
            var edit = proposal.Edits[i];
            if (edit.Op is PatchOp.Replace or PatchOp.Delete && string.IsNullOrWhiteSpace(edit.BaseHash))
                throw new ToolException(ToolErrors.InvalidInput, $"input.edits[{i}].baseHash: {edit.Op.ToWireName()} needs the block's hash from read_document");
            var bytes = System.Text.Encoding.UTF8.GetByteCount(edit.Markdown ?? string.Empty);
            if (bytes > CollabPatchRequest.MaxEditMarkdownBytes)
                throw new ToolException(ToolErrors.InvalidInput, $"input.edits[{i}].markdown: at most {CollabPatchRequest.MaxEditMarkdownBytes / 1024} KiB");
            total += bytes;
        }
        if (total > MaxPatchMarkdownBytes)
            throw new ToolException(ToolErrors.InvalidInput, $"input.edits: at most {MaxPatchMarkdownBytes / 1024} KiB of Markdown in all");
    }

    /// <summary>The Markdown one proposal may carry in all (C7's 512 KiB body).</summary>
    public const int MaxPatchMarkdownBytes = 512 * 1024 - 16 * 1024;

    /// <summary>
    /// Sends one patch. A 503 is sent again under the same suggestion ID, and <c>already-applied</c> after that means
    /// it went in: what it did is read from the document. A direct patch refused as a large deletion answers null (nothing
    /// was applied). Any other refusal removes the stored suggestion (nothing reached the document). No answer at all
    /// (still unavailable after the last try, or cancelled) is settled from the document (<see cref="SettleUnansweredAsync"/>),
    /// <paramref name="settled"/> runs for what went in, and the failure is thrown on. <paramref name="before"/> is the
    /// document as the edits were made against it, to measure what a direct patch removed when its answer is lost.
    /// </summary>
    private async Task<CollabPatchResult?> SendAsync(
        Guid documentId, Suggestion suggestion, CollabPatchRequest request, Projection before, Func<CollabPatchResult, Task> settled,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TrySendAsync(documentId, suggestion, request, before, cancellationToken);
        }
        catch (Exception ex) when (ex is CollabUnavailableException or OperationCanceledException)
        {
            await SettleUnansweredAsync(documentId, suggestion, request, before, settled);
            throw;
        }
    }

    /// <summary>
    /// A patch sent without an answer may have gone in: a timeout or a 503 after the change was applied, or a caller that
    /// stopped waiting. Left as it is, the stored suggestion would be pending with no blocks, so nobody could accept or
    /// reject the marks it put in the document. So it is read from the document, without the caller's token: a suggestion
    /// found there records its blocks (every edit counts as applied), a direct patch the edits the document shows, and one
    /// that didn't go in is removed. What went in is then counted as an answered patch's is (<paramref name="settled"/>: a
    /// direct patch's deletion ledger and the sections that read what it changed). When even that read fails, it stays as
    /// it is and the failure is logged; <see cref="Pipeline.Sweeps.SuggestionOrphanSweep"/> settles it later from the
    /// stored projection.
    /// </summary>
    private async Task SettleUnansweredAsync(
        Guid documentId, Suggestion suggestion, CollabPatchRequest request, Projection before, Func<CollabPatchResult, Task> settled)
    {
        CollabPatchResult found;
        try
        {
            found = await FromDocumentAsync(documentId, request, before, CancellationToken.None);
            var blocks = found.Projection.Suggestions.FirstOrDefault(s => s.Id == suggestion.Id)?.Blocks ?? [];
            var conflicts = found.Conflicts.ToDictionary(c => c.Edit, c => c.Reason);
            suggestion.RecordPatch(Enumerable.Range(0, request.Edits.Count).ToList(), request.Mode == CollabPatchMode.Direct,
                found.Applied, conflicts, blocks, Now());
            if (!suggestion.AnyApplied)
                suggestions.Remove(suggestion);
            await suggestions.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Patch {SuggestionId} of document {DocumentId} had no answer; read from the document, {Applied} of {Count} edits went in",
                suggestion.Id, documentId, found.Applied.Count, request.Edits.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Patch {SuggestionId} of document {DocumentId} had no answer, and the document couldn't be read to settle it",
                suggestion.Id, documentId);
            return;
        }
        if (found.Applied.Count == 0)
            return;
        try
        {
            await settled(found);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Patch {SuggestionId} of document {DocumentId} went in without an answer, and what it changed couldn't be recorded",
                suggestion.Id, documentId);
        }
    }

    private async Task<CollabPatchResult?> TrySendAsync(
        Guid documentId, Suggestion suggestion, CollabPatchRequest request, Projection before, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await collab.PatchAsync(documentId, request, cancellationToken);
            }
            catch (CollabUnavailableException ex) when (attempt < PatchTries)
            {
                logger.LogWarning("Patch {SuggestionId} of document {DocumentId} met an unavailable collab service ({Message}); sending it again",
                    request.SuggestionId, documentId, ex.Message);
                await Task.Delay(RetryDelay * attempt, cancellationToken);
            }
            catch (CollabRequestException ex) when (ex.Kind == CollabErrorKind.AlreadyApplied && attempt > 1)
            {
                return await FromDocumentAsync(documentId, request, before, cancellationToken);
            }
            catch (CollabRequestException ex) when (ex.IsLargeDeletion && request.Mode == CollabPatchMode.Direct)
            {
                return null;
            }
            catch (CollabRequestException ex)
            {
                suggestions.Remove(suggestion);
                await suggestions.SaveChangesAsync(CancellationToken.None);
                throw ex.Kind == CollabErrorKind.Conflict
                    ? new ToolException(ToolErrors.Conflict, "The document changed while the edits were sent, or is in the trash; read it again.")
                    : ex.ToProblem();
            }
        }
    }

    /// <summary>
    /// The answer to a patch that went in without its answer: a suggestion went in when the document holds it (every
    /// edit counts as applied); a direct patch, edit by edit, when the document shows it, with what it removed measured
    /// between <paramref name="before"/> and the document now over the patch's scope (<see cref="SectionWords.Deletion"/>).
    /// </summary>
    private async Task<CollabPatchResult> FromDocumentAsync(
        Guid documentId, CollabPatchRequest request, Projection before, CancellationToken cancellationToken)
    {
        var projection = await collab.GetProjectionAsync(documentId, cancellationToken);
        var inDocument = projection.Suggestions.Any(s => s.Id == request.SuggestionId);
        var scope = projection.Blocks.Where(b => b.SectionId == request.SectionId).ToList();
        var applied = new List<int>();
        var conflicts = new List<CollabPatchConflict>();
        for (var i = 0; i < request.Edits.Count; i++)
        {
            if (request.Mode == CollabPatchMode.Suggest ? inDocument : DirectEdits.Shows(scope, request.Edits[i]))
                applied.Add(i);
            else
                conflicts.Add(new CollabPatchConflict(i, "not-applied"));
        }
        var deletion = request.Mode == CollabPatchMode.Direct && applied.Count > 0
            ? SectionWords.Deletion(ScopeOf(before, request.SectionId), ScopeOf(projection, request.SectionId))
            : null;
        return new CollabPatchResult(applied, conflicts, projection, null) { Deletion = deletion };
    }

    private static IReadOnlyList<SectionBlock> ScopeOf(Projection projection, Guid? sectionId) =>
        projection.Blocks.Where(b => b.SectionId == sectionId).Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList();

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
