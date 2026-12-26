using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Authorization;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// Accepts or rejects a suggestion, or only its edits on some blocks, through the collab service (the only place that
/// changes suggestion marks), then records the outcome by block: the blocks that left its pending set between the
/// projection before and after were accepted or rejected (CONTRACTS C11). Every call names the blocks: a whole
/// suggestion is its recorded blocks (<see cref="Suggestion.KnownBlocks"/>), never its ID alone, so marks someone
/// else put under its ID elsewhere in the document are left alone. An accepted edit changes the section's content: its
/// dependents are marked inputs changed, and a stale Watch section is up to date again. A suggestion
/// whose text is gone (the collab service had nothing to accept) is Orphaned, and answers 409
/// <c>suggestion-resolved</c>.
/// </summary>
public sealed class SuggestionResolver(
    ICollabClient collab,
    ISuggestionRepository suggestions,
    ILiveSectionRepository sections,
    IDocumentRepository documents,
    SectionChanges changes,
    SectionNotifier notifier,
    PersonSuggestions people,
    Pipeline.Runs.SectionReviews reviews,
    DeletionLedger ledger,
    Microsoft.Extensions.Options.IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<SuggestionResolver> logger)
{
    /// <param name="before">
    /// The projection the caller read before resolving, if any: for a suggestion outside any section, the sections its
    /// accepted blocks were in (a deleted block is only there) are passed the change too. Its author hears about the
    /// outcome when someone else settles a person's suggestion (C20.4).
    /// </param>
    /// <param name="byPerson">
    /// False through the tool layer: an agent's accept or reject isn't a person's review, so it doesn't reset deletion
    /// ledgers (C25.3), and an agent can't clear the guardrail by rejecting what it was made to suggest instead.
    /// </param>
    public async Task ResolveAsync(
        Domain.Users.User user, Document document, Suggestion suggestion, bool accept, IReadOnlyList<string>? blocks,
        CancellationToken cancellationToken, Projection? before = null, bool byPerson = true)
    {
        if (!suggestion.IsPending)
            throw new SuggestionResolvedException(suggestion.Status);
        LiveSectionAccess.RequireEditable(document);
        var known = suggestion.KnownBlocks();
        var requested = blocks is { Count: > 0 } ? blocks : null;
        if (requested is not null && !requested.Any(known.Contains))
            throw new InvalidPatchException("None of these blocks hold this suggestion.");
        // The blocks this call may touch: those asked for, or all of them, but only ever its recorded ones (C11).
        var scope = (requested ?? (IEnumerable<string>)known).Where(known.Contains)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        CollabResolveResult? result = null;
        DeletionAllowance? allowance = null;
        IReadOnlyList<SectionBlock>? original = null;
        if (scope.Count > 0)
        {
            try
            {
                // A tool accepting earlier suggestions must not bypass the deletion budget for direct edits.
                // Check again here because other edits may have used that budget since the proposal was made.
                if (accept && !byPerson && suggestion.AuthorKind != SuggestionAuthorKind.Person)
                {
                    before = await collab.GetProjectionAsync(document.Id, cancellationToken);
                    original = ScopeBlocks(before, suggestion.SectionId);
                    allowance = await CheckDeletionAsync(suggestion, scope, original, cancellationToken);
                }
                result = await collab.ResolveSuggestionAsync(document.Id, suggestion.Id,
                    new CollabResolveRequest(accept ? CollabResolveAction.Accept : CollabResolveAction.Reject, scope, user.Id),
                    cancellationToken);
            }
            catch (CollabRequestException refusal)
            {
                throw refusal.ToProblem();
            }
        }

        // What this call did, as the collab service says (CONTRACTS C3, C11): never worked out by
        // comparing projections, so a concurrent resolve can't be counted as this one's.
        var resolved = result is null ? []
            : (result.ResolvedBlocks ?? suggestion.Blocks.Where(b => !result.RemainingBlocks.Contains(b)).ToList()).Where(known.Contains).ToList();
        var now = time.GetUtcNow().UtcDateTime;
        if (resolved.Count == 0)
        {
            // Its marks in its own blocks are gone (marks under its ID elsewhere don't count): the orphan rule.
            var projection = result?.Projection ?? await collab.GetProjectionAsync(document.Id, cancellationToken);
            if (!(projection.Suggestions.FirstOrDefault(s => s.Id == suggestion.Id)?.Blocks.Any(known.Contains) ?? false))
            {
                // No marks left: the orphan rule, whatever blocks were sent.
                await SettleWithoutMarksAsync(suggestion, now, cancellationToken);
                throw new SuggestionResolvedException(suggestion.Status, "This suggestion's text is no longer in the document.");
            }
            throw new SuggestionResolvedException(suggestion.Status, "These blocks were already accepted or rejected.");
        }

        if (allowance is not null && original is not null)
        {
            // Only count the blocks this call actually resolved. A concurrent resolution has its own result.
            var after = ScopeBlocks(result!.Projection, suggestion.SectionId);
            var deletion = SectionWords.Deletion(original.Where(b => resolved.Contains(b.Id)), after.Where(b => resolved.Contains(b.Id)));
            if (deletion.RemovedWords > 0)
            {
                deletion = deletion with { TotalWords = allowance.CurrentWords };
                if (suggestion.SectionId is { } sectionId)
                    await ledger.RecordAsync(sectionId, allowance, deletion, false, CancellationToken.None);
                else
                    await ledger.RecordDocumentAsync(document.Id, allowance, deletion, CancellationToken.None);
            }
        }
        var changed = suggestion.ResolveBlocks(accept, resolved, result!.RemainingBlocks, user.Id, now);
        for (var attempt = 1; ; attempt++)
        {
            await SkipItemsIfDroppedAsync(suggestion, now, cancellationToken);
            try
            {
                await suggestions.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (ConflictException) when (attempt < SaveTries)
            {
                // Another request saved first. The collab service did change the document for this one: reloaded,
                // this call's own blocks are recorded again, and the answer stands.
                suggestion.ResolveBlocks(accept, resolved, stillPending: null, user.Id, now);
            }
        }
        if (changed)
        {
            document.MarkEdited(user.Id);
            await documents.SaveChangesAsync(cancellationToken);
        }
        await RefreshSectionAsync(suggestion, changed, cancellationToken);
        if (changed && suggestion.SectionId is null)
            await RefreshSectionsOfBlocksAsync(SectionsOf(resolved, before, result.Projection), cancellationToken);
        await people.ResolvedAsync(document, suggestion, user.Id, cancellationToken);
        // A person reviewed its sections (C25.3), and sections waiting for people's suggestions may run (C20.5).
        await reviews.ResolvedAsync(suggestion, resolved, result.Projection, before, cancellationToken, byPerson);
        logger.LogInformation("{Action} {Count} blocks of suggestion {SuggestionId} of document {DocumentId}: {Status}",
            accept ? "Accepted" : "Rejected", resolved.Count, suggestion.Id, document.Id, suggestion.Status);
    }

    /// <summary>
    /// Takes back what <paramref name="user"/> just accepted or rejected in <paramref name="blocks"/>, through the collab
    /// service, which knows what the text was (CONTRACTS C7). The blocks it reopened wait again; an accept taken back
    /// changes the section's content, as the accept did.
    /// </summary>
    public async Task UndoAsync(
        Domain.Users.User user, Document document, Suggestion suggestion, IReadOnlyList<string> blocks, CancellationToken cancellationToken)
    {
        LiveSectionAccess.RequireEditable(document);
        var known = suggestion.KnownBlocks();
        var scope = blocks.Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
        if (scope.Count == 0)
            throw new InvalidPatchException("None of these blocks held this suggestion.");
        CollabUndoResult result;
        try
        {
            result = await collab.UndoSuggestionAsync(document.Id, suggestion.Id, scope, user.Id, cancellationToken);
        }
        catch (CollabRequestException refusal) when (refusal.IsTooLate)
        {
            throw new UndoExpiredException();
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        var changedBack = suggestion.Reopen(result.ReopenedBlocks);
        for (var attempt = 1; ; attempt++)
        {
            if (suggestion.SectionId is { } sectionId)
            {
                foreach (var item in await sections.ListItemsAsync(sectionId, SectionItemState.Skipped, cancellationToken))
                {
                    if (item.SuggestionId == suggestion.Id)
                        item.ReturnToAdded();
                }
            }
            try
            {
                await suggestions.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (ConflictException) when (attempt < SaveTries)
            {
                // Another request saved first (it is reloaded). The document holds these blocks' suggestion again.
                suggestion.Reopen(result.ReopenedBlocks);
            }
        }
        if (changedBack)
        {
            document.MarkEdited(user.Id);
            await documents.SaveChangesAsync(cancellationToken);
        }
        await RefreshSectionAsync(suggestion, changedBack, cancellationToken);
        if (changedBack && suggestion.SectionId is null)
            await RefreshSectionsOfBlocksAsync(SectionsOf(result.ReopenedBlocks, result.Projection), cancellationToken);
        await people.ReopenedAsync(suggestion, cancellationToken);
        logger.LogInformation("Took back {Count} blocks of suggestion {SuggestionId} of document {DocumentId}",
            result.ReopenedBlocks.Count, suggestion.Id, document.Id);
    }

    private static List<SectionBlock> ScopeBlocks(Projection projection, Guid? sectionId) =>
        projection.Blocks.Where(b => b.SectionId == sectionId)
            .Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList();

    private async Task<DeletionAllowance?> CheckDeletionAsync(
        Suggestion suggestion, IReadOnlyList<string> scope, IReadOnlyList<SectionBlock> original, CancellationToken ct)
    {
        var edits = suggestion.Edits.Where(e => e.Status == SuggestionEditStatus.Pending &&
            e.Op is "delete" or "replace" && scope.Contains(e.Block)).ToDictionary(e => e.Block);
        if (edits.Count == 0) return null;
        var allowance = suggestion.SectionId is { } sectionId
            ? await ledger.AllowanceAsync(sectionId, original, ct)
            : await ledger.DocumentAllowanceAsync(suggestion.DocumentId, original, ct);
        var projected = original.Select(b => edits.TryGetValue(b.Id, out var edit)
            ? b with { Text = edit.Op == "delete" ? string.Empty : VisibleText.Of(edit.Markdown) }
            : b);
        var deletion = SectionWords.Deletion(original, projected);
        if (deletion.TotalWords > 0 && (double)deletion.RemovedWords / deletion.TotalWords > allowance.Share)
            throw new SuggestionNeedsPersonException([allowance.Tightened ? EditReason.CumulativeDeletion : EditReason.LargeDeletion]);
        return allowance;
    }

    /// <summary>The live sections holding any of <paramref name="blocks"/>, before or after the change.</summary>
    private static IReadOnlyList<Guid> SectionsOf(IReadOnlyCollection<string> blocks, params Projection?[] projections) =>
        projections.OfType<Projection>()
            .SelectMany(p => p.Blocks.Where(b => b.SectionId is not null && blocks.Contains(b.Id)).Select(b => b.SectionId!.Value)
                .Concat(p.Sections.Where(s => s.Blocks.Any(blocks.Contains)).Select(s => s.SectionId)))
            .Distinct()
            .ToList();

    /// <summary>
    /// Content of these sections changed through a suggestion that isn't theirs (a person's, accepted): a stale Watch
    /// section is up to date again, and the sections that read them are marked (C20.4, as for any accept).
    /// </summary>
    private async Task RefreshSectionsOfBlocksAsync(IReadOnlyList<Guid> sectionIds, CancellationToken cancellationToken)
    {
        if (sectionIds.Count == 0)
            return;
        var list = await sections.ListByIdsAsync(sectionIds, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        await SectionWrites.SaveAsync(sections, list, s => s.RecordChange(now), cancellationToken);
        foreach (var section in list)
        {
            await notifier.SettleAsync(section, cancellationToken);
            await changes.UpstreamChangedAsync(section.Id, cancellationToken);
        }
    }

    /// <summary>Saves that lose the race with another request for the same suggestion are tried this many times.</summary>
    public const int SaveTries = 3;

    /// <summary>
    /// A suggestion with no marks left in the document (CONTRACTS C11). A direct-mode patch that went in
    /// (its run stopped before recording it) is Accepted and passed on. Otherwise the orphan rule: Orphaned when
    /// nothing was ever accepted. The entries of one people deleted are passed over; those of one that never reached
    /// the document wait for the next run again.
    /// </summary>
    /// <exception cref="SuggestionResolvedException">Another writer settled it meanwhile (it is reloaded).</exception>
    internal async Task SettleWithoutMarksAsync(Suggestion suggestion, DateTime now, CancellationToken cancellationToken)
    {
        var contentChanged = false;
        var mode = await suggestions.AppliedModeAsync(suggestion.DocumentId, suggestion.Id, cancellationToken);
        if (mode == "direct")
        {
            suggestion.ReconcileApplied(now);
            contentChanged = true;
        }
        else
            suggestion.Orphan(now);
        if (mode is null && suggestion.SectionId is { } sectionId)
        {
            foreach (var item in await sections.ListItemsAsync(sectionId, SectionItemState.Added, cancellationToken))
            {
                if (item.SuggestionId == suggestion.Id)
                    item.ReturnToPending();
            }
        }
        else
            await SkipItemsIfDroppedAsync(suggestion, now, cancellationToken);
        try
        {
            await suggestions.SaveChangesAsync(cancellationToken);
        }
        catch (ConflictException)
        {
            throw new SuggestionResolvedException(suggestion.Status, "Someone else resolved this suggestion at the same time.");
        }
        await RefreshSectionAsync(suggestion, contentChanged, cancellationToken);
    }

    /// <summary>
    /// A patch of the assistant or an agent that went in as a suggestion without its answer (CONTRACTS C11): every edit
    /// counts as applied, and it holds the blocks the document shows it in, so people can accept or reject it.
    /// </summary>
    /// <exception cref="SuggestionResolvedException">Another writer settled it meanwhile (it is reloaded).</exception>
    internal async Task RecordFromDocumentAsync(Suggestion suggestion, IReadOnlyList<string> blocks, DateTime now, CancellationToken cancellationToken)
    {
        var positions = Enumerable.Range(0, suggestion.Edits.Count).ToList();
        suggestion.RecordPatch(positions, direct: false, positions, new Dictionary<int, string>(), blocks, now);
        try
        {
            await suggestions.SaveChangesAsync(cancellationToken);
        }
        catch (ConflictException)
        {
            throw new SuggestionResolvedException(suggestion.Status, "Someone else settled this suggestion at the same time.");
        }
        await RefreshSectionAsync(suggestion, contentChanged: false, cancellationToken);
    }

    /// <summary>Entries of a suggestion that ended Rejected or Orphaned are passed over, not written again.</summary>
    private async Task SkipItemsIfDroppedAsync(Suggestion suggestion, DateTime now, CancellationToken cancellationToken)
    {
        if (suggestion.Status is not (SuggestionStatus.Rejected or SuggestionStatus.Orphaned) || suggestion.SectionId is not { } sectionId)
            return;
        foreach (var item in await sections.ListItemsAsync(sectionId, SectionItemState.Added, cancellationToken))
        {
            if (item.SuggestionId == suggestion.Id)
                item.MarkSkipped(now);
        }
    }

    private static IReadOnlySet<string> PendingBlocks(Projection projection, Guid suggestionId) =>
        projection.Suggestions.FirstOrDefault(s => s.Id == suggestionId)?.Blocks.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();

    /// <summary>
    /// Recounts the section's pending suggestions; after accepted content, its dependents run and it is no longer
    /// stale. Once nothing waits, a section whose own update was rejected is kept as written. When the last pending suggestion of an Add new items section is resolved and entries still wait (past
    /// the cap), the section is marked inputs-changed once, so its rhythm writes them (C11).
    /// </summary>
    private async Task RefreshSectionAsync(Suggestion suggestion, bool contentChanged, CancellationToken cancellationToken)
    {
        await people.SettleAsync(suggestion, cancellationToken);
        if (suggestion.SectionId is not { } sectionId || await sections.GetByIdAsync(sectionId, cancellationToken) is not { } section)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        // A run may change the section at the same time: apply this to its newest version, counting on each try.
        await SectionWrites.SaveAsync(sections, [section], async s =>
        {
            if (contentChanged)
                s.RecordChange(now);
            var pending = await suggestions.CountPendingBySectionAsync(s.Id, cancellationToken);
            if (pending == 0 && s.Mode != LiveSectionMode.AddItems &&
                suggestion is { AuthorKind: SuggestionAuthorKind.Section, IsPending: false, RejectedBlocks.Count: > 0 })
                s.KeepAsWritten(now);
            if (pending == 0 && s.PendingSuggestions > 0 && s.Mode == LiveSectionMode.AddItems && s.InputsChangedAt is null)
            {
                var current = s.SourceIds().ToHashSet();
                var waiting = (await sections.ListItemsAsync(s.Id, SectionItemState.Pending, cancellationToken)).Any(i => current.Contains(i.SourceId));
                if (waiting)
                    s.MarkInputsChanged(Arxtic.Domain.Pipeline.TriggerType.SourceChange, now, options.Value.Debounce);
            }
            s.SetPendingSuggestions(pending);
        }, cancellationToken);
        await notifier.SettleAsync(section, cancellationToken);
        if (contentChanged)
            await changes.UpstreamChangedAsync(section.Id, cancellationToken);
    }
}
