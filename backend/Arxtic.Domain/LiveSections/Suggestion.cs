using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.LiveSections;

/// <summary>Who proposed a suggestion (C12 <c>author.kind</c>).</summary>
public enum SuggestionAuthorKind
{
    Section,
    Assistant,
    Agent,
    Person
}

public enum SuggestionStatus
{
    /// <summary>At least one edit waits for a person.</summary>
    Pending,

    /// <summary>Every edit was accepted (or applied directly).</summary>
    Accepted,

    /// <summary>Every edit was rejected.</summary>
    Rejected,

    /// <summary>Resolved, with some edits accepted and some rejected.</summary>
    PartiallyAccepted,

    /// <summary>A newer run of the section replaced it.</summary>
    Superseded,

    /// <summary>People deleted all of its text before anyone resolved it.</summary>
    Orphaned
}

public enum SuggestionEditVerdict
{
    Ok,

    /// <summary>Shown with a warning (CONTRACTS C8 reasons); never applied directly.</summary>
    Flagged
}

public enum SuggestionEditStatus
{
    Pending,
    Accepted,
    Rejected,

    /// <summary>The collab service didn't apply it: its block changed or is gone (<see cref="SuggestionEdit.ConflictReason"/>).</summary>
    Conflict
}

/// <summary>Why someone rejected a suggestion, if they said so: the section's next runs are told.</summary>
public enum RejectReason
{
    /// <summary>What it says is wrong.</summary>
    Wrong,

    /// <summary>It doesn't belong in this section.</summary>
    NotRelevant,

    /// <summary>It says what the source says, but the source is wrong.</summary>
    SourceWrong,

    /// <summary>The text stays the way it is worded.</summary>
    KeepWording
}

/// <summary>
/// The source excerpt behind an edit. The quote, URL and fetch time are copied, so the citation stays
/// readable after its snapshot is pruned. <paramref name="InText"/> is false for a quote that only lines removed from the
/// source hold, as a deletion may cite: a rejected change holds while the source goes on saying (or not saying) it.
/// <paramref name="Disagrees"/>: it doesn't support the edit but says something else, in an input listed after the one the
/// edit follows.
/// </summary>
public sealed record SuggestionCitation(
    Guid? SourceId,
    Guid? SnapshotId,
    Guid? SectionId,
    string Name,
    string Quote,
    string? Url,
    DateTimeOffset? FetchedAt,
    bool Verified,
    bool InText = true,
    bool Disagrees = false);

/// <summary>
/// Metadata of a suggestion in a document: who made it, its summary, status and edits. The text lives in
/// the document as suggestion marks, which only the collab service changes. <see cref="Blocks"/> are the document
/// blocks it touched when last seen, for partial acceptance.
/// </summary>
public class Suggestion
{
    public const int MaxSummaryLength = 300;
    public const int MaxAuthorNameLength = 200;

    private readonly List<SuggestionEdit> _edits = [];

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid? SectionId { get; private set; }
    public Guid? RunId { get; private set; }
    public SuggestionAuthorKind AuthorKind { get; private set; }
    public Guid? AuthorUserId { get; private set; }
    public string AuthorName { get; private set; } = string.Empty;
    public string Summary { get; private set; } = string.Empty;
    public SuggestionStatus Status { get; private set; }

    /// <summary>The document blocks that still hold it (its pending blocks), as last seen.</summary>
    public IReadOnlyList<string> Blocks { get; private set; } = [];

    /// <summary>Its blocks people accepted (or that went in directly).</summary>
    public IReadOnlyList<string> AcceptedBlocks { get; private set; } = [];

    /// <summary>Its blocks people rejected.</summary>
    public IReadOnlyList<string> RejectedBlocks { get; private set; } = [];

    /// <summary>Its patch was sent in direct mode (applied at once), not as suggestion marks.</summary>
    public bool Direct { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? ResolvedAt { get; private set; }

    /// <summary>Who resolved it; null when it was applied automatically, superseded or orphaned.</summary>
    public Guid? ResolvedByUserId { get; private set; }

    /// <summary>Why it was rejected, if the person who did said so.</summary>
    public RejectReason? RejectReason { get; private set; }

    public IReadOnlyList<SuggestionEdit> Edits => _edits;

    public bool IsPending => Status == SuggestionStatus.Pending;

    private Suggestion() { } // For EF Core

    private Suggestion(
        Guid id, Guid workspaceId, Guid documentId, Guid? sectionId, Guid? runId, SuggestionAuthorKind authorKind,
        Guid? authorUserId, string authorName, string summary, DateTime now)
    {
        if (id == Guid.Empty || workspaceId == Guid.Empty || documentId == Guid.Empty)
            throw new RuleException(400, "Suggestion, workspace and document ids are required");

        Id = id;
        WorkspaceId = workspaceId;
        DocumentId = documentId;
        SectionId = sectionId;
        RunId = runId;
        AuthorKind = authorKind;
        AuthorUserId = authorUserId;
        AuthorName = Cut(authorName, MaxAuthorNameLength) ?? "Arxtic";
        Summary = Cut(summary, MaxSummaryLength) ?? string.Empty;
        Status = SuggestionStatus.Pending;
        CreatedAt = now;
    }

    /// <summary>A section run's suggestion, before its patch is sent. Edits start Pending.</summary>
    public static Suggestion ForSectionRun(
        Guid id, Guid workspaceId, Guid documentId, Guid sectionId, Guid runId, string sectionTitle, string summary,
        IReadOnlyList<SuggestionEditDraft> edits, DateTime now)
    {
        var suggestion = new Suggestion(id, workspaceId, documentId, sectionId, runId, SuggestionAuthorKind.Section, null,
            sectionTitle, summary, now);
        for (var i = 0; i < edits.Count; i++)
            suggestion._edits.Add(new SuggestionEdit(id, i, edits[i]));
        return suggestion;
    }

    /// <summary>
    /// An agent's or the assistant's suggestion (CONTRACTS C26.3), before its patch is sent: in a live section, or in
    /// document scope (no section). <paramref name="userId"/> is the person it acts for, null for a weekly check, which
    /// nobody asked for (C12.3); <paramref name="authorName"/> what it is shown as ("Claude (Alice's agent)", "Arxtic for
    /// Alice"). Edits start Pending.
    /// </summary>
    public static Suggestion ForAuthor(
        Guid id, Guid workspaceId, Guid documentId, Guid? sectionId, SuggestionAuthorKind kind, Guid? userId, string authorName,
        string summary, IReadOnlyList<SuggestionEditDraft> edits, DateTime now)
    {
        if (kind is not (SuggestionAuthorKind.Agent or SuggestionAuthorKind.Assistant))
            throw new RuleException(400, "Only an agent's or the assistant's suggestion is made this way");
        if (userId == Guid.Empty || (userId is null && kind == SuggestionAuthorKind.Assistant))
            throw new ArgumentException("The assistant's suggestion acts for a person", nameof(userId));
        var suggestion = new Suggestion(id, workspaceId, documentId, sectionId, null, kind, userId, authorName, summary, now);
        for (var i = 0; i < edits.Count; i++)
            suggestion._edits.Add(new SuggestionEdit(id, i, edits[i]));
        return suggestion;
    }

    /// <summary>
    /// A person's suggestion (CONTRACTS C20.4), made when they enter suggesting mode: no section and no blocks yet.
    /// What they type is marked with its ID in the document, which is its record (<see cref="FollowDocument"/>).
    /// </summary>
    public static Suggestion ForPerson(Guid id, Guid workspaceId, Guid documentId, Guid userId, string name, DateTime now)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("A person's suggestion needs its author", nameof(userId));
        return new Suggestion(id, workspaceId, documentId, null, null, SuggestionAuthorKind.Person, userId, name, "", now);
    }

    /// <summary>
    /// A pending suggestion of <paramref name="userId"/>'s with nothing of it accepted or rejected yet: suggesting mode
    /// keeps using it (C20.4).
    /// </summary>
    public bool IsOpenFor(Guid userId) =>
        IsPending && AuthorKind == SuggestionAuthorKind.Person && AuthorUserId == userId && AcceptedBlocks.Count == 0 && RejectedBlocks.Count == 0;

    /// <summary>
    /// A person's suggestion follows the document (C20.4): <paramref name="pending"/> are the blocks the document's
    /// projection lists for its ID, each with its op (<c>insert</c> for a new block, <c>replace</c> for marks inside
    /// one). Each block has one edit, Ok and without citations; blocks already accepted or rejected keep theirs. While
    /// the document still holds some of it, the edits of blocks it no longer holds go (the person deleted that part);
    /// when it holds none, they stay for the orphan rule. The summary is generated from the edits. Returns the blocks
    /// it holds for the first time.
    /// </summary>
    public IReadOnlyList<string> FollowDocument(IReadOnlyList<(string Block, string Op)> pending)
    {
        if (AuthorKind == SuggestionAuthorKind.Section)
            throw new InvalidOperationException("A section run's suggestion is recorded from its patch.");
        if (!IsPending)
            return [];
        var resolved = AcceptedBlocks.Concat(RejectedBlocks).ToHashSet(StringComparer.Ordinal);
        var current = pending.Where(p => !string.IsNullOrWhiteSpace(p.Block) && !resolved.Contains(p.Block))
            .DistinctBy(p => p.Block, StringComparer.Ordinal).ToList();
        var added = new List<string>();
        foreach (var (block, op) in current)
        {
            if (_edits.Any(e => e.Block == block))
                continue;
            var edit = new SuggestionEdit(Id, _edits.Count == 0 ? 0 : _edits.Max(e => e.Position) + 1,
                new SuggestionEditDraft(block, op, null, SuggestionEditVerdict.Ok, [], []));
            edit.SetBlocks([block]);
            _edits.Add(edit);
            added.Add(block);
        }
        if (current.Count > 0)
        {
            var held = current.Select(p => p.Block).ToHashSet(StringComparer.Ordinal);
            _edits.RemoveAll(e => e.Status == SuggestionEditStatus.Pending && !held.Contains(e.Block));
        }
        Blocks = current.Select(p => p.Block).ToList();
        var count = _edits.Count;
        Summary = Cut($"{AuthorName} suggested changes to {count} block{(count == 1 ? "" : "s")}", MaxSummaryLength) ?? string.Empty;
        return added;
    }

    /// <summary>
    /// Records what the collab service did with the edits sent in one patch (by position): applied ones become
    /// Accepted when sent directly and stay Pending as suggestions; the others are conflicts. <paramref name="editBlocks"/>
    /// are each applied edit's own document blocks, from the patch answer's projection (the target of a replace or
    /// delete, the blocks an insert added); <paramref name="blocks"/> all that hold the suggestion. Then settles the
    /// status: Pending while any edit waits, Accepted when all that were applied went in directly.
    /// </summary>
    public void RecordPatch(
        IReadOnlyList<int> positions, bool direct, IReadOnlyCollection<int> applied, IReadOnlyDictionary<int, string> conflicts,
        IReadOnlyList<string> blocks, DateTime now, IReadOnlyDictionary<int, IReadOnlyList<string>>? editBlocks = null)
    {
        Direct = direct;
        for (var i = 0; i < positions.Count; i++)
        {
            var edit = _edits[positions[i]];
            if (applied.Contains(i))
            {
                edit.SetStatus(direct ? SuggestionEditStatus.Accepted : SuggestionEditStatus.Pending);
                edit.SetBlocks(editBlocks?.GetValueOrDefault(i) ?? (edit.Op is "replace" or "delete" ? [edit.Block] : []));
            }
            else
                edit.MarkConflict(conflicts.GetValueOrDefault(i) ?? "not-applied");
        }
        Blocks = direct ? [] : blocks.ToList();
        if (direct)
            AcceptedBlocks = AcceptedBlocks.Concat(_edits.Where(e => e.Status == SuggestionEditStatus.Accepted).SelectMany(e => e.Blocks))
                .Distinct(StringComparer.Ordinal).ToList();
        // Nothing applied at all leaves it Pending: the run removes a suggestion that never reached the document.
        if (_edits.Any(e => e.Status == SuggestionEditStatus.Pending) || !_edits.Any(e => e.Status == SuggestionEditStatus.Accepted))
            return;
        Status = SuggestionStatus.Accepted;
        ResolvedAt = now;
    }

    /// <summary>Whether any edit made it into the document, as a suggestion or directly.</summary>
    public bool AnyApplied => _edits.Any(e => e.Status is SuggestionEditStatus.Pending or SuggestionEditStatus.Accepted);

    /// <summary>
    /// A person accepted or rejected blocks of it (CONTRACTS C11): <paramref name="resolved"/> are the
    /// blocks the collab service says this call resolved, <paramref name="stillPending"/> those that hold it now (null
    /// after a reload: the blocks recorded then, less these). Edits follow their blocks. Once no block is pending it is
    /// Accepted (all accepted), Rejected (all rejected) or PartiallyAccepted. A suggestion another request settled
    /// meanwhile takes these blocks too, and its status is worked out again. Returns true when blocks were accepted, so
    /// the section's content changed. Only its recorded blocks (<see cref="KnownBlocks"/>) count: marks a client put
    /// under its ID in other blocks aren't its own, so they never keep it pending or become its outcome.
    /// </summary>
    public bool ResolveBlocks(
        bool accept, IReadOnlyCollection<string> resolved, IReadOnlyList<string>? stillPending, Guid userId, DateTime now)
    {
        var known = KnownBlocks();
        var own = resolved.Where(known.Contains).ToList();
        if (accept)
            AcceptedBlocks = AcceptedBlocks.Concat(own).Distinct(StringComparer.Ordinal).ToList();
        else
            RejectedBlocks = RejectedBlocks.Concat(own).Distinct(StringComparer.Ordinal).ToList();
        Blocks = (stillPending ?? Blocks.Where(b => !own.Contains(b))).Where(known.Contains).ToList();

        var accepted = AcceptedBlocks.ToHashSet(StringComparer.Ordinal);
        var rejected = RejectedBlocks.ToHashSet(StringComparer.Ordinal);
        foreach (var edit in _edits.Where(e => e.Status != SuggestionEditStatus.Conflict && e.Blocks.Count > 0))
        {
            if (!edit.Blocks.All(b => accepted.Contains(b) || rejected.Contains(b)))
                continue;
            edit.SetStatus(edit.Blocks.Any(accepted.Contains) ? SuggestionEditStatus.Accepted : SuggestionEditStatus.Rejected);
        }

        if (Blocks.Count == 0 && Status is SuggestionStatus.Pending or SuggestionStatus.Accepted or SuggestionStatus.Rejected
                or SuggestionStatus.PartiallyAccepted or SuggestionStatus.Orphaned)
        {
            // Edits whose blocks weren't named take the answer of the call that resolved the last block.
            foreach (var edit in _edits.Where(e => e.Status == SuggestionEditStatus.Pending))
                edit.SetStatus(accept ? SuggestionEditStatus.Accepted : SuggestionEditStatus.Rejected);
            Status = FromOutcomes() ?? Status;
            ResolvedAt ??= now;
            ResolvedByUserId ??= userId;
        }

        return accept && own.Count > 0;
    }

    /// <summary>
    /// An accept or reject of <paramref name="blocks"/> was taken back in the document (CONTRACTS C11): they wait again,
    /// with their edits. Returns true when accepted ones were among them, so the section's content changed back.
    /// </summary>
    public bool Reopen(IReadOnlyCollection<string> blocks)
    {
        var wasAccepted = AcceptedBlocks.Any(blocks.Contains);
        AcceptedBlocks = AcceptedBlocks.Where(b => !blocks.Contains(b)).ToList();
        RejectedBlocks = RejectedBlocks.Where(b => !blocks.Contains(b)).ToList();
        Blocks = Blocks.Concat(blocks).Distinct(StringComparer.Ordinal).ToList();
        foreach (var edit in _edits.Where(e => e.Status != SuggestionEditStatus.Conflict && (e.Blocks.Count == 0 || e.Blocks.Any(blocks.Contains))))
            edit.SetStatus(SuggestionEditStatus.Pending);
        Status = SuggestionStatus.Pending;
        ResolvedAt = null;
        ResolvedByUserId = null;
        RejectReason = null;
        return wasAccepted;
    }

    /// <summary>Whoever rejected it (or some of it) says why.</summary>
    public void Explain(RejectReason reason)
    {
        if (RejectedBlocks.Count == 0)
            throw new RuleException(409, "Only a rejected suggestion has a reason.");
        RejectReason = reason;
    }

    /// <summary>The status its recorded blocks and edits give: null when nothing was ever accepted or rejected.</summary>
    private SuggestionStatus? FromOutcomes()
    {
        var anyAccepted = AcceptedBlocks.Count > 0 || _edits.Any(e => e.Status == SuggestionEditStatus.Accepted);
        var anyRejected = RejectedBlocks.Count > 0 || _edits.Any(e => e.Status == SuggestionEditStatus.Rejected);
        return anyAccepted && anyRejected ? SuggestionStatus.PartiallyAccepted
            : anyAccepted ? SuggestionStatus.Accepted
            : anyRejected ? SuggestionStatus.Rejected
            : null;
    }

    /// <summary>
    /// Every block this suggestion ever held, as recorded from the collab service's answers (the patch's blocks and
    /// <c>editBlocks</c>, and what resolving them did): pending, resolved, or an edit's own. Resolving never goes
    /// beyond them (CONTRACTS C11).
    /// </summary>
    public IReadOnlySet<string> KnownBlocks() =>
        Blocks.Concat(AcceptedBlocks).Concat(RejectedBlocks).Concat(_edits.SelectMany(e => e.Blocks)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Its patch is about to be sent in direct mode (recorded with it, so a run that stops can be reconciled).</summary>
    public void MarkDirectPatch() => Direct = true;

    /// <summary>
    /// Its direct-mode patch was refused, with nothing applied, as removing too much of its section (CONTRACTS C7,
    /// C8): it is sent again under the same id as a suggestion, holding <paramref name="more"/> (the run's other edits)
    /// after its own, every edit flagged with <paramref name="reason"/>.
    /// </summary>
    public void SuggestInstead(IReadOnlyList<SuggestionEditDraft> more, string reason)
    {
        if (!IsPending || !Direct || _edits.Any(e => e.Status != SuggestionEditStatus.Pending))
            throw new InvalidOperationException("Only a direct patch that applied nothing can be suggested instead.");
        Direct = false;
        foreach (var draft in more)
            _edits.Add(new SuggestionEdit(Id, _edits.Count, draft));
        foreach (var edit in _edits)
            edit.Flag(reason);
    }

    /// <summary>
    /// A direct-mode patch that went in, though the run stopped before recording it (CONTRACTS C11, crash consistency):
    /// its edits count as applied.
    /// </summary>
    public void ReconcileApplied(DateTime now)
    {
        if (!IsPending)
            return;
        Direct = true;
        foreach (var edit in _edits.Where(e => e.Status == SuggestionEditStatus.Pending))
            edit.SetStatus(SuggestionEditStatus.Accepted);
        Blocks = [];
        Status = SuggestionStatus.Accepted;
        ResolvedAt = now;
    }

    /// <summary>A newer run of the section replaced it.</summary>
    public void Supersede(DateTime now) => Close(SuggestionStatus.Superseded, now);

    /// <summary>Its text is gone from the document.</summary>
    public void Orphan(DateTime now) => Close(SuggestionStatus.Orphaned, now);

    /// <summary>
    /// Ends it as <paramref name="status"/> (its marks are gone or rejected). Once some of its blocks were accepted, the
    /// status comes from the recorded blocks instead (C11): the rest didn't go in.
    /// </summary>
    private void Close(SuggestionStatus status, DateTime now)
    {
        if (!IsPending)
            return;
        var anyAccepted = AcceptedBlocks.Count > 0 || _edits.Any(e => e.Status == SuggestionEditStatus.Accepted);
        var unresolved = _edits.Any(e => e.Status == SuggestionEditStatus.Pending) || RejectedBlocks.Count > 0;
        foreach (var edit in _edits.Where(e => e.Status == SuggestionEditStatus.Pending))
            edit.SetStatus(SuggestionEditStatus.Rejected);
        Status = !anyAccepted ? status : unresolved ? SuggestionStatus.PartiallyAccepted : SuggestionStatus.Accepted;
        Blocks = [];
        ResolvedAt = now;
    }

    internal static string? Cut(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        return text.Length <= max ? text : text[..max];
    }
}

/// <summary>An edit as a run proposes it, before it is sent.</summary>
public sealed record SuggestionEditDraft(
    string Block,
    string Op,
    string? Markdown,
    SuggestionEditVerdict Verdict,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<SuggestionCitation> Citations);

/// <summary>One edit of a suggestion (<c>suggestion_edits</c>): its block, op, verdict and citations.</summary>
public class SuggestionEdit
{
    public Guid Id { get; private set; }
    public Guid SuggestionId { get; private set; }

    /// <summary>Its place in the run's patch.</summary>
    public int Position { get; private set; }

    /// <summary>The block it replaces or deletes, or inserts next to.</summary>
    public string Block { get; private set; } = string.Empty;

    /// <summary><c>replace</c>, <c>insert_after</c>, <c>insert_before</c> or <c>delete</c>.</summary>
    public string Op { get; private set; } = string.Empty;

    public string? Markdown { get; private set; }
    public SuggestionEditVerdict Verdict { get; private set; }
    public IReadOnlyList<string> Reasons { get; private set; } = [];
    public IReadOnlyList<SuggestionCitation> Citations { get; private set; } = [];
    public SuggestionEditStatus Status { get; private set; }

    /// <summary>The collab service's conflict reason (<c>hash-mismatch</c>, <c>missing-block</c>...).</summary>
    public string? ConflictReason { get; private set; }

    /// <summary>
    /// The document blocks it put the suggestion on, from the patch answer: its target for a replace or delete, the
    /// blocks it inserted for an insert. Accepting or rejecting those blocks resolves it.
    /// </summary>
    public IReadOnlyList<string> Blocks { get; private set; } = [];

    private SuggestionEdit() { } // For EF Core

    internal SuggestionEdit(Guid suggestionId, int position, SuggestionEditDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Block))
            throw new RuleException(400, "An edit names a block");

        Id = Guid.NewGuid();
        SuggestionId = suggestionId;
        Position = position;
        Block = draft.Block;
        Op = draft.Op;
        Markdown = draft.Markdown;
        Verdict = draft.Verdict;
        Reasons = draft.Reasons.ToList();
        Citations = draft.Citations.ToList();
        Status = SuggestionEditStatus.Pending;
    }

    internal void SetStatus(SuggestionEditStatus status) => Status = status;

    /// <summary>Shown with a warning for <paramref name="reason"/> too (it keeps its own reasons).</summary>
    internal void Flag(string reason)
    {
        Verdict = SuggestionEditVerdict.Flagged;
        if (!Reasons.Contains(reason))
            Reasons = [.. Reasons, reason];
    }

    internal void SetBlocks(IReadOnlyList<string> blocks) => Blocks = blocks.Distinct(StringComparer.Ordinal).ToList();

    internal void MarkConflict(string reason)
    {
        Status = SuggestionEditStatus.Conflict;
        ConflictReason = Suggestion.Cut(reason, 100);
    }
}
