using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>
/// Notifications from comments (CONTRACTS C19.7, C23.1), each only to people whose level on the document is Comment
/// or more now:
/// <list type="bullet">
/// <item><c>Mention</c>: the people a comment mentions (never its author).</item>
/// <item><c>CommentReply</c>: the thread's author and everyone who wrote in it, except the new comment's author.</item>
/// <item><c>CommentAdded</c>: the document's creator, when someone else starts a thread.</item>
/// <item><c>CommentAssigned</c>: the person someone else assigned a thread to (C19.8).</item>
/// </list>
/// Someone mentioned is told once, as a mention, rather than also as a reply. One unread notification per person,
/// thread and kind: a newer comment refreshes it. A failure is logged; the comment stays.
/// </summary>
public sealed class CommentNotifier(IDocumentAccessResolver resolver, IUserRepository users, NotificationSender sender)
{
    /// <param name="mentioned">The people the comment mentions who may read it (already checked).</param>
    public Task ThreadStartedAsync(
        DocumentCaller caller, CommentThread thread, Comment comment, IReadOnlyCollection<Guid> mentioned, CancellationToken cancellationToken) =>
        NotifyAsync(caller, thread, comment, mentioned,
            others: [caller.Document.CreatedByUserId], NotificationKind.CommentAdded, $"{Name(caller)} commented on {caller.Document.Title}",
            cancellationToken);

    /// <param name="mentioned">The people the reply mentions who may read it (already checked).</param>
    public Task RepliedAsync(
        DocumentCaller caller, CommentThread thread, Comment comment, IReadOnlyCollection<Guid> mentioned, CancellationToken cancellationToken) =>
        NotifyAsync(caller, thread, comment, mentioned,
            others: thread.Participants(), NotificationKind.CommentReply, $"{Name(caller)} replied in {caller.Document.Title}",
            cancellationToken);

    /// <summary>An edit mentions people it didn't before: only they are told.</summary>
    public Task MentionedAsync(
        DocumentCaller caller, CommentThread thread, Comment comment, IReadOnlyCollection<Guid> mentioned, CancellationToken cancellationToken) =>
        NotifyAsync(caller, thread, comment, mentioned, others: [], NotificationKind.CommentReply, "", cancellationToken);

    /// <summary>
    /// The thread was assigned to <paramref name="assignee"/> by someone else (checked as able to comment as it was
    /// assigned). The body is the thread's first comment still there.
    /// </summary>
    public Task AssignedAsync(DocumentCaller caller, CommentThread thread, Guid assignee, CancellationToken cancellationToken)
    {
        var first = thread.Comments.Where(c => !c.IsDeleted).OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).FirstOrDefault();
        return sender.TrySendAsync(
            [new NotificationDraft(thread.WorkspaceId, assignee, NotificationKind.CommentAssigned, NotificationSubject.Thread(thread.DocumentId, thread.Id),
                $"{Name(caller)} assigned you a comment in {caller.Document.Title}", first is null ? "" : CommentBody.Excerpt(first.Body), first?.Id,
                caller.User.Id)],
            cancellationToken);
    }

    private async Task NotifyAsync(
        DocumentCaller caller, CommentThread thread, Comment comment, IReadOnlyCollection<Guid> mentioned, IReadOnlyCollection<Guid> others,
        NotificationKind otherKind, string otherTitle, CancellationToken cancellationToken)
    {
        var author = caller.User.Id;
        var mentionTo = mentioned.Where(id => id != author).ToHashSet();
        var otherTo = others.Where(id => id != author && !mentionTo.Contains(id)).Distinct().ToList();
        // Mentioned people were checked as the comment was saved; the others are checked here.
        var readers = await CollaborationAccess.ReadersAsync(resolver, users, otherTo, thread.DocumentId, DocumentAccessLevel.Comment, cancellationToken);

        var excerpt = CommentBody.Excerpt(comment.Body);
        var subject = NotificationSubject.Thread(thread.DocumentId, thread.Id);
        var drafts = mentionTo
            .Select(id => new NotificationDraft(thread.WorkspaceId, id, NotificationKind.Mention, subject,
                $"{Name(caller)} mentioned you in {caller.Document.Title}", excerpt, comment.Id, author))
            .Concat(otherTo.Where(readers.ContainsKey)
                .Select(id => new NotificationDraft(thread.WorkspaceId, id, otherKind, subject, otherTitle, excerpt, comment.Id, author)))
            .ToList();
        await sender.TrySendAsync(drafts, cancellationToken);
    }

    private static string Name(DocumentCaller caller) => UserRef.From(caller.User).Name;
}
