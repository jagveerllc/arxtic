namespace Arxtic.Domain.Documents;

/// <summary>What a recorded change was.</summary>
public enum AppliedChangeKind
{
    Patch,
    Create,

    /// <summary>A person's suggestion the collab service registered (CONTRACTS C20.3), with its <c>user_id</c>.</summary>
    PersonSuggestion,

    /// <summary>A comment thread whose marks the collab service wrote (C19.3).</summary>
    CommentThread,

    /// <summary>
    /// A registered <see cref="PersonSuggestion"/> the collab service resolved all of (C20.3): only its author may
    /// write its id from then on, also after the document is loaded again.
    /// </summary>
    PersonSuggestionResolved
}

/// <summary>
/// A server-side change the collab service applied to a document: a patch (by its suggestion id) or the document's
/// creation. The collab service writes it in the same transaction as the state, so a change re-sent after a 503 is
/// known to be applied even once the document is unloaded (CONTRACTS C4, C7). It is also the registry of the IDs a
/// client may write as marks: people's suggestions (and which of them are resolved) and comment threads (C20.3). The
/// API never reads it; the rows go with their document.
/// </summary>
public class DocumentAppliedChange
{
    public Guid DocumentId { get; private set; }

    /// <summary>The suggestion id of a patch, or the document id of a create.</summary>
    public Guid ChangeId { get; private set; }

    public AppliedChangeKind Kind { get; private set; }

    /// <summary>A patch's mode as the collab service sent it, <c>suggest</c> or <c>direct</c>; null for a create.</summary>
    public string? Mode { get; private set; }

    public DateTime AppliedAt { get; private set; }

    /// <summary>Whose a <see cref="AppliedChangeKind.PersonSuggestion"/> is; null for the other kinds.</summary>
    public Guid? UserId { get; private set; }

    private DocumentAppliedChange() { } // For EF Core
}
