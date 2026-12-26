using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Collaboration;

public enum CommentThreadStatus
{
    Open,
    Resolved
}

/// <summary>Where a thread's comment marks are (CONTRACTS C19.4).</summary>
public enum CommentAnchorState
{
    /// <summary>Its marks are in the document.</summary>
    Anchored,

    /// <summary>All of its text was deleted: it is listed with its stored quote.</summary>
    Detached,

    /// <summary>A document-level thread: it never had marks.</summary>
    None
}

/// <summary>
/// A comment thread on a document (<c>comment_threads</c>, CONTRACTS C19.4): anchored to a range by <c>comment</c>
/// marks, which only the collab service writes, or on the whole document. Its comments are oldest first.
/// </summary>
public class CommentThread
{
    public const int MaxQuoteLength = 1000;

    private readonly List<Comment> _comments = [];

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public CommentThreadStatus Status { get; private set; }

    /// <summary>The anchored text as the collab service stored it (its first 1,000 characters); null without an anchor.</summary>
    public string? AnchorQuote { get; private set; }

    /// <summary>The blocks its marks were in when last seen.</summary>
    public IReadOnlyList<string> AnchorBlocks { get; private set; } = [];

    public CommentAnchorState AnchorState { get; private set; }

    /// <summary>The suggestion it discusses, shown with it in the Changes panel.</summary>
    public Guid? SuggestionId { get; private set; }

    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    /// <summary>The newest comment, resolve or reopen: threads are listed by it, newest first.</summary>
    public DateTime LastActivityAt { get; private set; }

    public DateTime? ResolvedAt { get; private set; }
    public Guid? ResolvedByUserId { get; private set; }

    /// <summary>The person the thread is assigned to (CONTRACTS C19.8): an action item for them; null when nobody is.</summary>
    public Guid? AssignedToUserId { get; private set; }

    /// <summary>Who assigned it, while it is assigned.</summary>
    public Guid? AssignedByUserId { get; private set; }

    public DateTime? AssignedAt { get; private set; }

    public IReadOnlyList<Comment> Comments => _comments;

    public bool IsAnchored => AnchorState != CommentAnchorState.None;

    private CommentThread() { } // For EF Core

    /// <summary>
    /// A new open thread. An anchored one starts with <paramref name="quote"/> as the client sent it, until the collab
    /// service's answer records what it marked (<see cref="Anchor"/>).
    /// </summary>
    public static CommentThread Start(
        Guid id, Guid workspaceId, Guid documentId, Guid userId, bool anchored, string? quote, Guid? suggestionId, DateTime now)
    {
        if (id == Guid.Empty || workspaceId == Guid.Empty || documentId == Guid.Empty || userId == Guid.Empty)
            throw new RuleException(400, "Thread, workspace, document and user ids are required");
        return new CommentThread
        {
            Id = id,
            WorkspaceId = workspaceId,
            DocumentId = documentId,
            CreatedByUserId = userId,
            Status = CommentThreadStatus.Open,
            AnchorState = anchored ? CommentAnchorState.Anchored : CommentAnchorState.None,
            AnchorQuote = anchored ? Text.Cut(quote, MaxQuoteLength) ?? string.Empty : null,
            SuggestionId = suggestionId,
            CreatedAt = now,
            UpdatedAt = now,
            LastActivityAt = now
        };
    }

    /// <summary>The collab service marked the range: the blocks it covers and its text.</summary>
    public void Anchor(IReadOnlyList<string> blocks, string quote, DateTime now)
    {
        if (!IsAnchored)
            throw new InvalidOperationException("A document-level thread has no anchor.");
        AnchorBlocks = blocks.Distinct(StringComparer.Ordinal).ToList();
        AnchorQuote = Text.Cut(quote, MaxQuoteLength) ?? string.Empty;
        AnchorState = CommentAnchorState.Anchored;
        UpdatedAt = now;
    }

    /// <summary>
    /// What the document's projection says about its marks (stored lazily, on a read): a thread the projection no
    /// longer lists is Detached, one it lists again (an undo) is Anchored, with the blocks it lists. Returns true when
    /// something changed.
    /// </summary>
    public bool ObserveMarks(bool inDocument, IReadOnlyList<string>? blocks, DateTime now)
    {
        if (!IsAnchored)
            return false;
        var state = inDocument ? CommentAnchorState.Anchored : CommentAnchorState.Detached;
        var newBlocks = inDocument && blocks is not null ? blocks.Distinct(StringComparer.Ordinal).ToList() : AnchorBlocks;
        if (state == AnchorState && newBlocks.SequenceEqual(AnchorBlocks, StringComparer.Ordinal))
            return false;
        AnchorState = state;
        AnchorBlocks = newBlocks;
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// Adds a comment (the first, or a reply). A reply to a resolved thread reopens it. <paramref name="viaAgent"/>: the
    /// agent that wrote it for its author, by name (an agent token's), when it came through MCP.
    /// </summary>
    public Comment AddComment(Guid authorUserId, string body, DateTime now, string? viaAgent = null)
    {
        var comment = new Comment(Guid.NewGuid(), Id, DocumentId, WorkspaceId, authorUserId, body, now, viaAgent);
        _comments.Add(comment);
        RecordReply(now);
        return comment;
    }

    /// <summary>
    /// What a new comment does to the thread: it is open, with activity now. Applying it again (after another writer
    /// saved the thread first) changes nothing more.
    /// </summary>
    public void RecordReply(DateTime now)
    {
        Reopen(now);
        LastActivityAt = now;
        UpdatedAt = now;
    }

    /// <summary>Resolves it; false when it already was.</summary>
    public bool Resolve(Guid userId, DateTime now)
    {
        if (Status == CommentThreadStatus.Resolved)
            return false;
        Status = CommentThreadStatus.Resolved;
        ResolvedAt = now;
        ResolvedByUserId = userId;
        LastActivityAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Opens it again; false when it was open.</summary>
    public bool Reopen(DateTime now)
    {
        if (Status == CommentThreadStatus.Open)
            return false;
        Status = CommentThreadStatus.Open;
        ResolvedAt = null;
        ResolvedByUserId = null;
        LastActivityAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// Assigns the thread to <paramref name="userId"/> (null takes the assignment off). Assigning a resolved thread
    /// opens it again: it is work to do. Returns false when nothing changed (the same person again, or nobody twice).
    /// </summary>
    public bool Assign(Guid? userId, Guid byUserId, DateTime now)
    {
        if (userId == Guid.Empty || byUserId == Guid.Empty)
            throw new RuleException(400, "Users are named by id");
        if (userId == AssignedToUserId && (userId is null || Status == CommentThreadStatus.Open))
            return false;
        if (userId is { } assignee)
        {
            Reopen(now);
            AssignedToUserId = assignee;
            AssignedByUserId = byUserId;
            AssignedAt = now;
        }
        else
        {
            AssignedToUserId = null;
            AssignedByUserId = null;
            AssignedAt = null;
        }
        LastActivityAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Whether someone other than its author wrote a comment in it that is still there.</summary>
    public bool HasRepliesFromOthers => _comments.Any(c => c.AuthorUserId != CreatedByUserId && !c.IsDeleted);

    /// <summary>Everyone who wrote in it, its author first.</summary>
    public IReadOnlyList<Guid> Participants() =>
        new[] { CreatedByUserId }.Concat(_comments.Select(c => c.AuthorUserId)).Distinct().ToList();

    /// <summary>A comment was edited or deleted.</summary>
    internal void Touch(DateTime now) => UpdatedAt = now;
}

/// <summary>
/// A comment (<c>comments</c>): plain text, with mentions in C2's syntax. Deleting one clears its body; it stays in the
/// thread as "Comment deleted". One an agent wrote for its author keeps the agent's name (<see cref="ViaAgent"/>).
/// </summary>
public class Comment
{
    public const int MaxBodyLength = 10_000;

    /// <summary>The longest <see cref="ViaAgent"/>: what someone called an API key, or a connected assistant's name.</summary>
    public const int MaxViaAgentLength = 80;

    private readonly List<CommentMention> _mentions = [];

    public Guid Id { get; private set; }
    public Guid ThreadId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid AuthorUserId { get; private set; }
    public string Body { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }
    public DateTime? EditedAt { get; private set; }
    public DateTime? DeletedAt { get; private set; }

    /// <summary>
    /// The agent that wrote it for <see cref="AuthorUserId"/> (CONTRACTS C19.5 <c>viaAgent</c>): the agent token's name,
    /// or the identity provider's client; null when the person wrote it in Arxtic.
    /// </summary>
    public string? ViaAgent { get; private set; }

    /// <summary>The people it mentions who could read it when it was written (they were told).</summary>
    public IReadOnlyList<CommentMention> Mentions => _mentions;

    public bool IsDeleted => DeletedAt is not null;

    private Comment() { } // For EF Core

    internal Comment(Guid id, Guid threadId, Guid documentId, Guid workspaceId, Guid authorUserId, string body, DateTime now, string? viaAgent = null)
    {
        if (authorUserId == Guid.Empty)
            throw new ArgumentException("The author is required", nameof(authorUserId));
        Id = id;
        ThreadId = threadId;
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        AuthorUserId = authorUserId;
        Body = ValidBody(body);
        CreatedAt = now;
        ViaAgent = Text.Cut(viaAgent, MaxViaAgentLength);
    }

    /// <summary>
    /// Replaces its text. <paramref name="viaAgent"/> is who wrote the new text for its author, so an edit made in the app
    /// (null) no longer shows the agent that wrote the first version.
    /// </summary>
    public void Edit(string body, DateTime now, string? viaAgent = null)
    {
        if (IsDeleted)
            throw new RuleException(409, "A deleted comment can't be edited.");
        Body = ValidBody(body);
        EditedAt = now;
        ViaAgent = Text.Cut(viaAgent, MaxViaAgentLength);
    }

    /// <summary>Clears it, keeping its place in the thread. Deleting twice is a no-op.</summary>
    public void Delete(DateTime now)
    {
        if (IsDeleted)
            return;
        Body = string.Empty;
        DeletedAt = now;
        _mentions.Clear();
    }

    /// <summary>Sets the people it mentions; returns those who weren't mentioned before.</summary>
    public IReadOnlyList<Guid> SetMentions(IEnumerable<Guid> userIds)
    {
        var wanted = userIds.Distinct().ToList();
        var before = _mentions.Select(m => m.UserId).ToHashSet();
        _mentions.RemoveAll(m => !wanted.Contains(m.UserId));
        var added = wanted.Where(id => !before.Contains(id)).ToList();
        foreach (var userId in added)
            _mentions.Add(new CommentMention(Id, userId));
        return added;
    }

    private static string ValidBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new RuleException(400, "A comment can't be empty");
        body = body.Trim();
        if (body.Length > MaxBodyLength)
            throw new RuleException(400, $"A comment is at most {MaxBodyLength} characters");
        return body;
    }
}

/// <summary>
/// One person's reaction to a comment (<c>comment_reactions</c>, CONTRACTS C19.8): one of <see cref="CommentReactions.All"/>,
/// at most once each per person. Reactions notify nobody.
/// </summary>
public class CommentReaction
{
    public Guid CommentId { get; private set; }
    public Guid UserId { get; private set; }

    /// <summary>The reaction's key, such as <c>thumbs-up</c>.</summary>
    public string Reaction { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    private CommentReaction() { } // For EF Core

    public CommentReaction(Guid commentId, Guid userId, string reaction, DateTime now)
    {
        if (commentId == Guid.Empty || userId == Guid.Empty)
            throw new RuleException(400, "Comment and user ids are required");
        if (!CommentReactions.IsKnown(reaction))
            throw new RuleException(400, $"Unknown reaction '{reaction}'");
        CommentId = commentId;
        UserId = userId;
        Reaction = reaction;
        CreatedAt = now;
    }
}

/// <summary>
/// The reactions people can add to comments (CONTRACTS C19.8), by key, in the order the web app offers them. A fixed
/// set: keys go in URLs, and each has a name for screen readers.
/// </summary>
public static class CommentReactions
{
    public const int MaxKeyLength = 20;

    /// <summary>Each reaction's key, emoji and name.</summary>
    public static readonly IReadOnlyList<(string Key, string Emoji, string Name)> All =
    [
        ("thumbs-up", "\U0001F44D", "Thumbs up"),
        ("heart", "\u2764\uFE0F", "Heart"),
        ("laugh", "\U0001F604", "Laugh"),
        ("tada", "\U0001F389", "Celebrate"),
        ("eyes", "\U0001F440", "Looking"),
        ("check", "\u2705", "Done")
    ];

    public static bool IsKnown(string? key) => key is not null && All.Any(r => r.Key == key);

    /// <summary>The position of a reaction in <see cref="All"/>, which orders a comment's reactions.</summary>
    public static int Order(string key)
    {
        for (var i = 0; i < All.Count; i++)
            if (All[i].Key == key)
                return i;
        return All.Count;
    }
}

/// <summary>A person a comment mentions (<c>comment_mentions</c>).</summary>
public class CommentMention
{
    public Guid CommentId { get; private set; }
    public Guid UserId { get; private set; }

    private CommentMention() { } // For EF Core

    internal CommentMention(Guid commentId, Guid userId)
    {
        CommentId = commentId;
        UserId = userId;
    }
}

/// <summary>
/// A person mentioned in a document's body (<c>document_mentions</c>, CONTRACTS C19.6): seen once per document, and
/// told once, when they could read it.
/// </summary>
public class DocumentMention
{
    public Guid DocumentId { get; private set; }
    public Guid UserId { get; private set; }
    public DateTime FirstSeenAt { get; private set; }
    public DateTime? NotifiedAt { get; private set; }

    private DocumentMention() { } // For EF Core

    public DocumentMention(Guid documentId, Guid userId, DateTime now)
    {
        DocumentId = documentId;
        UserId = userId;
        FirstSeenAt = now;
    }
}

internal static class Text
{
    /// <summary>Trimmed and cut to <paramref name="max"/> UTF-16 units, never inside a surrogate pair; null when blank.</summary>
    public static string? Cut(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        if (text.Length <= max)
            return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }
}
