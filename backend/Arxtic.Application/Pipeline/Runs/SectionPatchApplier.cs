using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// An edit a run sends: what goes to the collab service, what is kept about it, and whether it may be applied
/// directly (CONTRACTS C8: an Ok edit in Apply automatically, unless the patch is a large deletion).
/// </summary>
public sealed record PlannedEdit(CollabPatchEdit Wire, SuggestionEditDraft Draft, bool Direct);

/// <summary>
/// What applying a run's edits did. <see cref="Pending"/> waits for review, <see cref="Applied"/> went in directly
/// (with <see cref="Versions"/> before and after); either is null when it got nothing. <see cref="ConflictsOnly"/>
/// means every edit met a block that changed or went away meanwhile. <see cref="Written"/> are the entries that went
/// in, as a suggestion or directly. <see cref="Conflicts"/> are the edits that didn't go in, by block and reason, and
/// <see cref="Latest"/> the document as the last patch left it.
/// </summary>
public sealed record AppliedPatch(
    Suggestion? Pending, Suggestion? Applied, CollabVersionPair? Versions, bool ConflictsOnly, int Superseded,
    IReadOnlyList<LiveSectionItem> Written)
{
    public Suggestion? Primary => Pending ?? Applied;

    public IReadOnlyList<AppliedConflict> Conflicts { get; init; } = [];

    public Projection? Latest { get; init; }
}

/// <summary>An edit the collab service didn't apply: the block it was on and the C3 conflict reason.</summary>
public sealed record AppliedConflict(string Block, string Reason);

/// <summary>
/// Sends a run's edits to the collab service as one or two patches, under suggestion ids recorded beforehand:
/// <list type="number">
/// <item>Direct edits (<see cref="PlannedEdit.Direct"/>) are applied between versions. One whose block a person
/// changed since the run read it (<c>hash-mismatch</c>) isn't overwritten: it becomes a suggestion against the block
/// as it is now (the guardrail "touches a block a person edited"). The patch carries
/// <c>LiveSections:AutoDeleteThreshold</c>, tightened by what earlier direct patches removed since a person last
/// reviewed the section (<see cref="DeletionLedger"/>, C25.3): when the collab service, measuring it on the document,
/// finds it removes more of the section (409 <c>large-deletion</c>, nothing applied), the run's edits are all sent as
/// one suggestion under the same id instead, each flagged <c>CumulativeDeletion</c> when the ledger tightened the
/// share, else <c>LargeDeletion</c> (C7, C8). What a direct patch removed goes into the ledger.</item>
/// <item>The rest are sent as a suggestion. Each edit's own blocks are the collab service's <c>editBlocks</c>, so
/// accepting or rejecting a block resolves its edit (CONTRACTS C3, C11).</item>
/// </list>
/// Both ask the collab service to supersede the section's own earlier pending suggestions, by ID (<c>supersedeIds</c>,
/// C25.1): only those its runs made, never a person's, the assistant's or an agent's. The ones it rejected are then
/// marked Superseded. A patch the collab service may have applied without storing (503) is sent again with the same
/// suggestion id; 409 <c>already-applied</c> then means it went in, and what it did is read from the document.
/// The Add new items entries the run lists are marked Added when its first suggestion is stored, and stay Added with
/// the suggestion that went in, or go back to Pending when nothing did (C11), so a run that stops
/// mid-way never writes them twice.
/// </summary>
public sealed class SectionPatchApplier(
    ICollabClient collab,
    ISuggestionRepository suggestions,
    ILiveSectionRepository sections,
    DeletionLedger ledger,
    TimeProvider time,
    ILogger<SectionPatchApplier> logger)
{
    /// <summary>Tries of one patch when the collab service is unavailable, and the wait before the first retry.</summary>
    public const int PatchTries = 3;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Saves that meet a suggestion another writer changed are tried this many times.</summary>
    public const int SaveTries = 3;

    public async Task<AppliedPatch> ApplyAsync(
        LiveSection section, Document document, Guid runId, string summary, Projection read, IReadOnlyList<PlannedEdit> edits,
        CancellationToken cancellationToken, IReadOnlyList<LiveSectionItem>? entries = null)
    {
        entries ??= [];
        var direct = edits.Where(e => e.Direct).ToList();
        var suggest = edits.Where(e => !e.Direct).ToList();
        var superseded = new HashSet<Guid>();
        var latest = read;
        Suggestion? applied = null;
        CollabVersionPair? versions = null;
        var conflicts = new List<AppliedConflict>();
        var written = new List<LiveSectionItem>();
        // Only the section's own earlier suggestions are replaced (C25.1); read before this run records its own.
        var supersedeIds = await OwnPendingAsync(section.Id, cancellationToken);

        Suggestion? resent = null;
        if (direct.Count > 0)
        {
            var allowance = await ledger.AllowanceAsync(section.Id, SectionBlocks(read, section.Id), cancellationToken);
            applied = await RecordAsync(section, document, runId, summary, direct, entries, cancellationToken, directPatch: true);
            var result = await SendAsync(document.Id, applied, new CollabPatchRequest(
                section.Id, applied.Id, CollabPatchMode.Direct, direct.Select(e => e.Wire).ToList(), MaxDeletionShare: allowance.Share)
            {
                SupersedeIds = supersedeIds
            }, entries, cancellationToken);
            if (result is null)
            {
                // The collab service found it removes too much of the section and applied nothing: the whole patch
                // becomes one suggestion under the same id, as when the validator finds a large deletion (C7, C8). With
                // what earlier direct patches removed counted in, it is a cumulative deletion (C25.3).
                var reason = allowance.Tightened ? EditReason.CumulativeDeletion : EditReason.LargeDeletion;
                logger.LogInformation("Patch {SuggestionId} of section {SectionId} removes too much of it ({Reason}, at most {Share}); sending it as a suggestion",
                    applied.Id, section.Id, reason, allowance.Share);
                applied.SuggestInstead(suggest.Select(e => e.Draft).ToList(), reason);
                await suggestions.SaveChangesAsync(cancellationToken);
                suggest = [.. direct.Select(e => e with { Direct = false }), .. suggest];
                resent = applied;
                applied = null;
            }
            else
            {
                applied.RecordPatch(Positions(direct), direct: true, result.Applied, Reasons(result), [], Now(), EditBlocksOf(result));
                superseded.UnionWith(result.Superseded ?? []);
                versions = result.Versions;
                latest = result.Projection;

                // A block a person changed meanwhile: suggest the edit against it as it is now instead.
                var personEdited = false;
                foreach (var conflict in result.Conflicts)
                {
                    var edit = direct[conflict.Edit];
                    if (conflict.Reason == CollabConflictReasons.HashMismatch &&
                        latest.BlocksOf(section.Id).FirstOrDefault(b => b.Id == edit.Wire.Block) is { } now)
                    {
                        suggest.Add(edit with { Wire = edit.Wire with { BaseHash = now.Hash }, Direct = false });
                        personEdited = true;
                    }
                    else
                        conflicts.Add(new AppliedConflict(edit.Wire.Block, conflict.Reason));
                }
                // What went in counts toward the section's ledger; a person's edit found here is a review (C25.3).
                if (result.Applied.Count > 0 || personEdited)
                    await ledger.RecordAsync(section.Id, allowance, result.Deletion, personEdited, cancellationToken);
            }
        }

        Suggestion? pending = null;
        if (suggest.Count > 0)
        {
            // The entries are listed under the first suggestion stored; recorded under this one if that got nothing.
            // A refused direct patch is sent again as it was recorded, with the run's entries.
            pending = resent ?? await RecordAsync(section, document, runId, summary, suggest, applied is null ? entries : [], cancellationToken);
            var result = (await SendAsync(document.Id, pending, new CollabPatchRequest(
                section.Id, pending.Id, CollabPatchMode.Suggest, suggest.Select(e => e.Wire).ToList())
            {
                SupersedeIds = supersedeIds
            }, applied is null ? entries : [], cancellationToken))!;
            var blocks = result.Projection.Suggestions.FirstOrDefault(s => s.Id == pending.Id)?.Blocks ?? [];
            pending.RecordPatch(Positions(suggest), direct: false, result.Applied, Reasons(result), blocks, Now(), EditBlocksOf(result));
            superseded.UnionWith(result.Superseded ?? []);
            conflicts.AddRange(result.Conflicts.Select(c => new AppliedConflict(suggest[c.Edit].Wire.Block, c.Reason)));
            latest = result.Projection;
        }

        var anyApplied = (applied?.AnyApplied ?? false) || (pending?.AnyApplied ?? false);
        if (applied is { AnyApplied: false })
        {
            suggestions.Remove(applied);
            applied = null;
            versions = null;
        }
        if (pending is { AnyApplied: false })
        {
            suggestions.Remove(pending);
            pending = null;
        }
        // A patch that went in writes every listed entry, under the suggestion that holds it; none went in, none did.
        if ((pending ?? applied) is { } holder)
        {
            foreach (var entry in entries)
                entry.MarkAdded(holder.Id, Now());
            written.AddRange(entries);
        }
        else
        {
            foreach (var entry in entries)
                entry.ReturnToPending();
        }
        var marked = await SupersedeAsync(section.Id, superseded.Where(id => id != pending?.Id && id != applied?.Id).ToList(), cancellationToken);

        logger.LogInformation(
            "Applied section {SectionId}'s run {RunId}: {Direct} direct, {Pending} suggested, {Conflicts} conflicts, {Superseded} superseded",
            section.Id, runId, applied?.Edits.Count(e => e.Status == SuggestionEditStatus.Accepted) ?? 0,
            pending?.Edits.Count(e => e.Status == SuggestionEditStatus.Pending) ?? 0, conflicts.Count, marked);
        return new AppliedPatch(pending, applied, versions, !anyApplied && conflicts.Count > 0, marked, written)
        {
            Conflicts = conflicts,
            Latest = latest
        };
    }

    /// <summary>
    /// The section's pending suggestions its own runs made (C25.1): never a person's, the assistant's or an agent's.
    /// A direct one left unrecorded has no marks to reject, so it isn't one.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> OwnPendingAsync(Guid sectionId, CancellationToken cancellationToken) =>
        (await suggestions.ListPendingBySectionAsync(sectionId, cancellationToken))
            .Where(s => s.AuthorKind == SuggestionAuthorKind.Section && s.SectionId == sectionId && !s.Direct)
            .Select(s => s.Id)
            .Take(CollabPatchRequest.MaxSupersedeIds)
            .ToList();

    private static List<SectionBlock> SectionBlocks(Projection projection, Guid sectionId) =>
        projection.BlocksOf(sectionId).Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList();

    /// <summary>
    /// Stores the suggestion before its patch is sent, so a crash between the two leaves a record of it, with the
    /// run's entries marked Added under it in the same save.
    /// </summary>
    private async Task<Suggestion> RecordAsync(
        LiveSection section, Document document, Guid runId, string summary, IReadOnlyList<PlannedEdit> edits,
        IReadOnlyList<LiveSectionItem> entries, CancellationToken cancellationToken, bool directPatch = false)
    {
        var suggestion = Suggestion.ForSectionRun(
            Guid.NewGuid(), section.WorkspaceId, document.Id, section.Id, runId, section.Title, summary, edits.Select(e => e.Draft).ToList(), Now());
        if (directPatch)
            suggestion.MarkDirectPatch();
        await suggestions.AddAsync(suggestion, cancellationToken);
        foreach (var item in entries)
            item.MarkAdded(suggestion.Id, Now());
        await suggestions.SaveChangesAsync(cancellationToken);
        return suggestion;
    }

    /// <summary>The collab service's blocks for each applied edit, by position (null from one that doesn't say).</summary>
    private static Dictionary<int, IReadOnlyList<string>>? EditBlocksOf(CollabPatchResult result) =>
        result.EditBlocks is { } lists
            ? result.Applied.Where(i => i >= 0 && i < lists.Count).ToDictionary(i => i, i => lists[i])
            : null;

    /// <summary>
    /// Sends one patch. A definite refusal removes its stored suggestion again (nothing reached the document); a
    /// collab service that stays unavailable leaves it, for the orphan sweep to settle from what was applied. A direct
    /// patch refused as a large deletion (nothing applied either) answers null and keeps its suggestion, to be sent
    /// again as one.
    /// </summary>
    private async Task<CollabPatchResult?> SendAsync(
        Guid documentId, Suggestion suggestion, CollabPatchRequest request, IReadOnlyList<LiveSectionItem> entries, CancellationToken cancellationToken)
    {
        try
        {
            return await PatchAsync(documentId, request, cancellationToken);
        }
        catch (CollabRequestException ex) when (ex.IsLargeDeletion && request.Mode == CollabPatchMode.Direct)
        {
            return null;
        }
        catch (CollabRequestException ex) when (ex.Kind != CollabErrorKind.AlreadyApplied)
        {
            foreach (var item in entries)
                item.ReturnToPending();
            suggestions.Remove(suggestion);
            await suggestions.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken)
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
                // The earlier try went in, but its answer was lost: what it did is read from the document now.
                logger.LogInformation("Patch {SuggestionId} of document {DocumentId} was already applied", request.SuggestionId, documentId);
                return await FromDocumentAsync(documentId, request, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The answer to a patch that went in without its answer (CONTRACTS C11). A suggest-mode patch went
    /// in when its suggestion is in the document (every edit counts as applied; the blocks it holds are its own); a
    /// direct one, edit by edit, when the document shows its text. The suggestions it asked to supersede that are
    /// gone from the document were superseded.
    /// </summary>
    private async Task<CollabPatchResult> FromDocumentAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken)
    {
        var projection = await collab.GetProjectionAsync(documentId, cancellationToken);
        var appliedEdits = new List<int>();
        var conflicts = new List<CollabPatchConflict>();
        var inDocument = projection.Suggestions.Any(s => s.Id == request.SuggestionId);
        // A section run's patches are always in its section (document scope is for agents and the assistant).
        var sectionId = request.SectionId ?? throw new RuleException(400, "A section run's patch names its section.");
        var sectionBlocks = projection.BlocksOf(sectionId).ToList();
        for (var i = 0; i < request.Edits.Count; i++)
        {
            var shows = request.Mode == CollabPatchMode.Suggest ? inDocument : DirectEdits.Shows(sectionBlocks, request.Edits[i]);
            if (shows)
                appliedEdits.Add(i);
            else
                conflicts.Add(new CollabPatchConflict(i, "not-applied"));
        }
        var stillPending = projection.Suggestions.Select(s => s.Id).ToHashSet();
        var asked = (request.SupersedeIds ?? []).ToHashSet();
        var others = (await suggestions.ListPendingBySectionAsync(sectionId, cancellationToken))
            .Where(s => s.Id != request.SuggestionId && asked.Contains(s.Id) && !s.Direct && !stillPending.Contains(s.Id))
            .Select(s => s.Id)
            .ToList();
        return new CollabPatchResult(appliedEdits, conflicts, projection, null, others);
    }

    /// <summary>
    /// Marks the section's older pending suggestions Superseded, puts the entries they added that this run didn't
    /// write again back to Pending, and saves everything this run recorded. A suggestion another writer changed
    /// meanwhile (accepted at that moment) is reloaded and only superseded if still pending.
    /// </summary>
    private async Task<int> SupersedeAsync(Guid sectionId, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var marked = new HashSet<Guid>();
            foreach (var id in ids)
            {
                if (await suggestions.GetByIdAsync(id, cancellationToken) is { IsPending: true } old)
                {
                    old.Supersede(Now());
                    marked.Add(old.Id);
                }
            }
            if (marked.Count > 0)
            {
                foreach (var item in await sections.ListItemsAsync(sectionId, SectionItemState.Added, cancellationToken))
                {
                    if (item.SuggestionId is { } owner && marked.Contains(owner))
                        item.ReturnToPending();
                }
            }
            try
            {
                await suggestions.SaveChangesAsync(cancellationToken);
                return marked.Count;
            }
            catch (ConflictException) when (attempt < SaveTries)
            {
                // Reloaded by the repository: check again which are still pending.
            }
        }
    }

    private static List<int> Positions(IReadOnlyList<PlannedEdit> edits) => Enumerable.Range(0, edits.Count).ToList();

    private static Dictionary<int, string> Reasons(CollabPatchResult result) =>
        result.Conflicts.GroupBy(c => c.Edit).ToDictionary(g => g.Key, g => g.First().Reason);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}

/// <summary>Whether the document shows a direct edit, for a patch whose answer was lost.</summary>
public static class DirectEdits
{
    /// <summary>A replace's new text in its block, a delete's block gone, an insert's text next to its anchor.</summary>
    internal static bool Shows(IReadOnlyList<ProjectionBlock> blocks, CollabPatchEdit edit)
    {
        var index = -1;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i].Id == edit.Block)
                index = i;
        }
        var markdown = Normalize(edit.Markdown);
        return edit.Op switch
        {
            "delete" => index < 0,
            "replace" => index >= 0 && Normalize(blocks[index].Markdown) == markdown,
            "insert_after" => index >= 0 && index + 1 < blocks.Count && markdown.StartsWith(Normalize(blocks[index + 1].Markdown), StringComparison.Ordinal),
            "insert_before" => index > 0 && markdown.EndsWith(Normalize(blocks[index - 1].Markdown), StringComparison.Ordinal),
            _ => false
        };
    }

    private static string Normalize(string? markdown) =>
        string.Join(' ', (markdown ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
