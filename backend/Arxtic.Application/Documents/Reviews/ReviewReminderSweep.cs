using System.Globalization;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// Reminds owners of documents due for review (CONTRACTS C12.2), every <c>Worker:SweepIntervalMs</c>: once when a
/// review falls due and once more when it is overdue (<see cref="DocumentReview.OverdueAfter"/> later), each due date
/// once, as a <see cref="NotificationKind.ReviewDue"/> notification, which the daily digest carries to email. A reminder
/// is recorded before it is sent, so two workers send it once; one whose owner can't edit the document now (they left,
/// or are a Viewer) is recorded and not sent. Documents in the trash are left until they come back.
/// </summary>
public sealed class ReviewReminderSweep(
    IDocumentReviewRepository reviews,
    IDocumentRepository documents,
    IDocumentAccessResolver resolver,
    IUserRepository users,
    NotificationSender sender,
    TimeProvider time,
    ILogger<ReviewReminderSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 200;

    public string Name => "document review reminders";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var due = await reviews.ListRemindersDueAsync(now, BatchSize, cancellationToken);
        var told = 0;
        foreach (var candidate in due)
        {
            try
            {
                if (await RemindAsync(candidate, now, cancellationToken))
                    told++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't remind the owner of document {DocumentId} about its review", candidate.Review.DocumentId);
            }
        }
        if (told > 0)
            logger.LogInformation("Reminded {Count} document owners about reviews", told);
    }

    private async Task<bool> RemindAsync(ReviewReminderCandidate candidate, DateTime now, CancellationToken cancellationToken)
    {
        var review = candidate.Review;
        var (days, _) = DocumentReview.EffectiveInterval(review.IntervalDays, candidate.ProjectIntervalDays);
        if (review.OwnerUserId is not { } ownerId || review.ReminderDue(now, days) is not { } reminder)
            return false;
        if (!await reviews.TryMarkRemindedAsync(review.DocumentId, ownerId, reminder.DueAt, reminder.Reminder, cancellationToken))
            return false;
        if (await documents.GetByIdAsync(review.DocumentId, cancellationToken) is not { IsTrashed: false } document
            || await users.GetByIdAsync(ownerId, cancellationToken) is not { } owner
            || await resolver.ResolveAsync(owner.Sub, document.Id, cancellationToken) is not { IsGuest: false, Level: DocumentAccessLevel.Edit })
            return false;

        var (title, body) = Text(document, review, reminder.Reminder, reminder.DueAt, days);
        await sender.TrySendAsync(
            [new NotificationDraft(document.WorkspaceId, ownerId, NotificationKind.ReviewDue, NotificationSubject.Document(document.Id), title, body)],
            cancellationToken);
        return true;
    }

    /// <summary>What the reminder says: the title, and when it was last verified or that it never was.</summary>
    public static (string Title, string Body) Text(Document document, DocumentReview review, ReviewReminder reminder, DateTime dueAt, int days)
    {
        var every = days == 1 ? "every day" : $"every {days} days";
        if (review.VerifiedAt is not { } verified)
            return (reminder == ReviewReminder.Overdue
                    ? $"{document.Title} still hasn't been verified"
                    : $"Review {document.Title}: you own it, and it hasn't been verified yet",
                $"Check that it's right, then verify it. It's due for review {every}.");
        var edited = document.LastEditedAt is { } at && at > verified ? " People have edited it since." : string.Empty;
        return (reminder == ReviewReminder.Overdue
                ? $"{document.Title} is overdue for review"
                : $"{document.Title} is due for review",
            $"Last verified on {Day(verified)}, due {Day(dueAt)}.{edited} Check that it's still right, then verify it.");
    }

    private static string Day(DateTime value) => value.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
}
