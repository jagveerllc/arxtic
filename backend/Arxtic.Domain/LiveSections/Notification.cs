using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.LiveSections;

/// <summary>What a notification is about (CONTRACTS C23.1 <c>Notification.kind</c>).</summary>
public enum NotificationKind
{
    /// <summary>
    /// A suggestion is waiting for review: a live section's (<see cref="Notification.SectionId"/>), or a person's,
    /// the assistant's or an agent's (<see cref="Notification.SuggestionId"/>, no section).
    /// </summary>
    ChangesWaiting,

    /// <summary>A Watch section's inputs changed.</summary>
    SectionStale,

    /// <summary>A live section's run failed for good.</summary>
    SectionFailing,

    /// <summary>A source that live sections of the document read can't be read any more (<see cref="Sources.Source.IsUnreadable"/>).</summary>
    SourceUnreadable,

    /// <summary>Someone mentioned the person in a comment (<see cref="Notification.ThreadId"/>) or in the document's body.</summary>
    Mention,

    /// <summary>Someone replied in a thread the person started or wrote in.</summary>
    CommentReply,

    /// <summary>Someone started a thread on a document the person created.</summary>
    CommentAdded,

    /// <summary>Someone shared a document with the person directly.</summary>
    ShareInvitation,

    /// <summary>Someone else accepted, rejected or partly accepted the person's suggestion.</summary>
    SuggestionResolved,

    /// <summary>Someone assigned the person a comment thread (<see cref="Notification.ThreadId"/>).</summary>
    CommentAssigned,

    /// <summary>
    /// A document the person owns is due (or overdue) for review (CONTRACTS C12.2): the review sweep tells its owner
    /// once when it falls due and once more when it is overdue. Its subject is the document.
    /// </summary>
    ReviewDue,

    /// <summary>Someone who reads the document asks for its waiting changes to be reviewed. Its subject is the document.</summary>
    ReviewRequested,

    /// <summary>
    /// A weekly report that goes to the person was made (CONTRACTS C12.4). Its subject is the document. The report's own
    /// email tells them too.
    /// </summary>
    WeeklyReport
}

/// <summary>
/// What a notification is about, which is also what keeps it unique while unread (CONTRACTS C23.1): one unread
/// notification per person, kind and subject. A live section kind names the section; a comment kind the thread; a
/// share invitation or a mention in the body only the document; a suggestion kind the suggestion.
/// </summary>
public sealed record NotificationSubject(Guid DocumentId, Guid? SectionId = null, Guid? ThreadId = null, Guid? SuggestionId = null)
{
    public static NotificationSubject Section(Guid documentId, Guid sectionId) => new(documentId, SectionId: sectionId);

    public static NotificationSubject Thread(Guid documentId, Guid threadId) => new(documentId, ThreadId: threadId);

    public static NotificationSubject Suggestion(Guid documentId, Guid suggestionId) => new(documentId, SuggestionId: suggestionId);

    public static NotificationSubject Document(Guid documentId) => new(documentId);
}

/// <summary>
/// An entry in a person's inbox, about a document of one workspace (the person may be a guest there). A subject has at
/// most one unread notification of each kind per person: a newer event refreshes it instead of adding another.
/// </summary>
public class Notification
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 1000;

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid UserId { get; private set; }
    public NotificationKind Kind { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid? SectionId { get; private set; }

    /// <summary>The comment thread of a comment kind.</summary>
    public Guid? ThreadId { get; private set; }

    /// <summary>The comment that caused it, most recently.</summary>
    public Guid? CommentId { get; private set; }

    /// <summary>The suggestion of a suggestion kind.</summary>
    public Guid? SuggestionId { get; private set; }

    /// <summary>
    /// Who caused it, most recently: the person, or the person whose agent did; null for the app's own (a section run).
    /// Account erasure deletes the notifications a person caused, whose text names them or their agent.
    /// </summary>
    public Guid? ActorUserId { get; private set; }

    public string Title { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }
    public DateTime? ReadAt { get; private set; }

    public NotificationSubject Subject => new(DocumentId, SectionId, ThreadId, SuggestionId);

    private Notification() { } // For EF Core

    public Notification(
        Guid workspaceId, Guid userId, NotificationKind kind, Guid documentId, Guid? sectionId, string title, string body, DateTime now)
        : this(workspaceId, userId, kind, new NotificationSubject(documentId, sectionId), title, body, now)
    {
    }

    public Notification(
        Guid workspaceId, Guid userId, NotificationKind kind, NotificationSubject subject, string title, string body, DateTime now,
        Guid? commentId = null, Guid? actorUserId = null)
    {
        if (workspaceId == Guid.Empty || userId == Guid.Empty || subject.DocumentId == Guid.Empty)
            throw new RuleException(400, "Workspace, user and document ids are required");

        Id = Guid.NewGuid();
        WorkspaceId = workspaceId;
        UserId = userId;
        Kind = kind;
        DocumentId = subject.DocumentId;
        SectionId = subject.SectionId;
        ThreadId = subject.ThreadId;
        SuggestionId = subject.SuggestionId;
        Refresh(title, body, now, commentId, actorUserId);
    }

    /// <summary>
    /// A newer event of the same kind, by <paramref name="actorUserId"/> (with <paramref name="commentId"/>): the text,
    /// time, comment and actor are the newer event's (the actor goes with the text that names them), and it is unread
    /// again.
    /// </summary>
    public void Refresh(string title, string body, DateTime now, Guid? commentId, Guid? actorUserId)
    {
        Title = Suggestion.Cut(title, MaxTitleLength) ?? "Arxtic";
        Body = Suggestion.Cut(body, MaxBodyLength) ?? string.Empty;
        CreatedAt = now;
        ReadAt = null;
        CommentId = commentId;
        ActorUserId = actorUserId;
    }

    public void MarkRead(DateTime now) => ReadAt ??= now;
}

/// <summary>Which of a person's notifications: by default all of them.</summary>
/// <param name="Unread">Only those they haven't read.</param>
/// <param name="Kinds">Only these kinds.</param>
/// <param name="Since">Only those that came after this time.</param>
/// <param name="Until">Only those that had come by this time.</param>
public sealed record NotificationFilter(
    bool Unread = false, IReadOnlyCollection<NotificationKind>? Kinds = null, DateTime? Since = null, DateTime? Until = null);

public interface INotificationRepository
{
    /// <summary>A page of the person's notifications in every workspace, newest first (then by id).</summary>
    Task<ListPage<Notification>> ListAsync(
        Guid userId, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken = default);

    /// <summary>Everyone with an unread notification of these kinds that came after <paramref name="from"/>, up to <paramref name="to"/>, and when their newest one came.</summary>
    Task<IReadOnlyDictionary<Guid, DateTime>> ListUnreadPeopleAsync(
        IReadOnlyCollection<NotificationKind> kinds, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>Marks the person's notifications read (at once): those with these ids, or without ids all of them.</summary>
    Task MarkReadAsync(Guid userId, IReadOnlyCollection<Guid>? ids, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>The person's unread notification of this kind about exactly this subject, if any.</summary>
    Task<Notification?> FindUnreadAsync(
        Guid userId, NotificationKind kind, NotificationSubject subject, CancellationToken cancellationToken = default);

    Task AddAsync(Notification notification, CancellationToken cancellationToken = default);

    /// <summary>Deletes the notifications about a comment thread, which is gone (at once).</summary>
    Task DeleteByThreadAsync(Guid threadId, CancellationToken cancellationToken = default);

    /// <summary>Marks everyone's unread notifications of these kinds about exactly this subject read: what they asked for is done.</summary>
    Task MarkReadAsync(
        NotificationSubject subject, IReadOnlyCollection<NotificationKind> kinds, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves. Throws <see cref="DuplicateNotificationException"/>, having discarded the new notifications, when one of
    /// them is a second unread notification of its person, kind and subject (another event saved the first at the same
    /// moment): the caller looks again, and refreshes the one it now finds.
    /// </summary>
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A new notification met an unread one of the same person, kind and subject that another event saved at the same
/// moment (CONTRACTS C23.1: the database keeps one). The new ones were discarded; look again and refresh.
/// </summary>
public sealed class DuplicateNotificationException()
    : Exception("Another notification of this kind and subject was saved at the same time.")
{
    /// <summary>How many times a writer looks again before giving up.</summary>
    public const int Attempts = 3;
}
