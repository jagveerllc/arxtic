using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Notifications;

/// <summary>
/// A notification to send: to whom, its kind and subject (which keep it unique while unread), its text, and the comment
/// and person behind it.
/// </summary>
public sealed record NotificationDraft(
    Guid WorkspaceId,
    Guid UserId,
    NotificationKind Kind,
    NotificationSubject Subject,
    string Title,
    string Body,
    Guid? CommentId = null,
    Guid? ActorUserId = null);

/// <summary>Shows saved notifications on their people's phones and computers, where they turned that on (CONTRACTS C23.4).</summary>
public interface INotificationPush
{
    Task ShowAsync(IReadOnlyList<Notification> notifications, CancellationToken cancellationToken);
}

/// <summary>
/// Saves notifications with their deduplication (CONTRACTS C23.1): a person's unread notification of the same kind
/// and subject is refreshed (its text and time, unread again) instead of adding another. The database holds one unread
/// notification per person, kind and subject, so two events at the same moment can't add two: the one that comes
/// second looks again and refreshes the first's. Callers decide who may be told.
/// </summary>
public sealed class NotificationSender(
    INotificationRepository notifications,
    INotificationPush push,
    TimeProvider time,
    ILogger<NotificationSender> logger)
{
    public async Task SendAsync(IReadOnlyList<NotificationDraft> drafts, CancellationToken cancellationToken)
    {
        if (drafts.Count == 0)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        var sent = new List<Notification>();
        for (var attempt = 1; ; attempt++)
        {
            sent.Clear();
            foreach (var draft in drafts.DistinctBy(d => (d.UserId, d.Kind, d.Subject)))
            {
                var unread = await notifications.FindUnreadAsync(draft.UserId, draft.Kind, draft.Subject, cancellationToken);
                if (unread is not null)
                    unread.Refresh(draft.Title, draft.Body, now, draft.CommentId, draft.ActorUserId);
                else
                {
                    unread = new Notification(draft.WorkspaceId, draft.UserId, draft.Kind, draft.Subject, draft.Title, draft.Body, now,
                        draft.CommentId, draft.ActorUserId);
                    await notifications.AddAsync(unread, cancellationToken);
                }
                sent.Add(unread);
            }
            try
            {
                await notifications.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DuplicateNotificationException) when (attempt < DuplicateNotificationException.Attempts)
            {
                // Another event notified one of these people at the same moment: refresh the notification it saved.
            }
        }
        logger.LogInformation("Notified {Count} people: {Kinds}", sent.Count, string.Join(", ", sent.Select(n => n.Kind).Distinct()));
        await push.ShowAsync(sent, cancellationToken);
    }

    /// <summary>
    /// What everyone's unread notifications of these kinds about <paramref name="subject"/> asked for is done, by whoever:
    /// they are read now. A failure is logged, as for <see cref="TrySendAsync"/>.
    /// </summary>
    public async Task TrySettleAsync(NotificationSubject subject, IReadOnlyCollection<NotificationKind> kinds, CancellationToken cancellationToken)
    {
        if (kinds.Count == 0)
            return;
        try
        {
            await notifications.MarkReadAsync(subject, kinds, time.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't mark notifications of document {DocumentId} read ({Kinds})", subject.DocumentId, string.Join(", ", kinds));
        }
    }

    /// <summary>
    /// <see cref="SendAsync"/>, logging a failure instead of throwing it: what caused the notifications (a comment, an
    /// accepted suggestion) is already saved, and a lost notification mustn't fail it.
    /// </summary>
    public async Task TrySendAsync(IReadOnlyList<NotificationDraft> drafts, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(drafts, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't save {Count} notifications ({Kinds})", drafts.Count, string.Join(", ", drafts.Select(d => d.Kind).Distinct()));
        }
    }
}
