using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// Where a reviewed document stands (CONTRACTS C12.2 <c>DocumentReview</c>), on every document and summary: its state
/// and due date, its owner, the interval that applies, the last verification, and whether people (not live sections)
/// changed its text since.
/// </summary>
public sealed record DocumentReviewView(
    ReviewState State,
    DateTime DueAt,
    UserRef? Owner,
    int IntervalDays,
    ReviewIntervalSource IntervalSource,
    DateTime? VerifiedAt,
    UserRef? VerifiedBy,
    bool ChangedSinceVerified);

/// <summary>One verification in a document's history (C12.2 <c>Verification</c>).</summary>
public sealed record VerificationView(Guid Id, UserRef VerifiedBy, string? Note, DateTime VerifiedAt);

/// <summary>
/// A document's review settings and history (C12.2 <c>GET …/review</c>): the state (null while it isn't reviewed), the
/// document's own interval and its project's, the one that applies, the newest verifications, when it was last checked
/// against its sources (C12.3), and what the caller may do.
/// </summary>
public sealed record DocumentReviewDetailView(
    Guid DocumentId,
    DocumentReviewView? Review,
    int? IntervalDays,
    int? ProjectIntervalDays,
    int EffectiveIntervalDays,
    ReviewIntervalSource IntervalSource,
    IReadOnlyList<VerificationView> Verifications,
    DateTime? CheckedAt,
    bool CanVerify,
    bool CanAssign);

/// <summary>A project's review settings (C12.2 <c>GET …/projects/{id}/review-settings</c>).</summary>
public sealed record ProjectReviewSettingsView(Guid ProjectId, int? IntervalDays, int DefaultIntervalDays, bool WeeklyChecks);

/// <summary>Builds review views: the rows, their projects' intervals and the people they name, in a few reads.</summary>
public sealed class DocumentReviewViews(IDocumentReviewRepository reviews, IUpdateJobRepository jobs, IUserRepository users, TimeProvider time)
{
    /// <summary>The reviews of these documents, by document id; documents that aren't reviewed are left out.</summary>
    public async Task<IReadOnlyDictionary<Guid, DocumentReviewView>> ForAsync(IReadOnlyCollection<Document> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
            return new Dictionary<Guid, DocumentReviewView>();
        var rows = await reviews.GetManyAsync(documents.Select(d => d.Id).ToList(), cancellationToken);
        var reviewed = documents.Where(d => rows.TryGetValue(d.Id, out var row) && row.IsReviewed).ToList();
        if (reviewed.Count == 0)
            return new Dictionary<Guid, DocumentReviewView>();
        var intervals = await reviews.GetProjectIntervalsAsync(reviewed.Select(d => d.ProjectId).Distinct().ToList(), cancellationToken);
        var people = await PeopleAsync(reviewed.SelectMany(d => new[] { rows[d.Id].OwnerUserId, rows[d.Id].VerifiedByUserId }), cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        return reviewed.ToDictionary(d => d.Id, d => View(d, rows[d.Id], intervals.TryGetValue(d.ProjectId, out var days) ? days : null, people, now)!);
    }

    /// <summary>The settings, state and history of one document.</summary>
    public async Task<DocumentReviewDetailView> DetailAsync(
        Document document, DocumentReview? row, bool canVerify, bool canAssign, CancellationToken cancellationToken)
    {
        var projectDays = (await reviews.GetProjectIntervalsAsync([document.ProjectId], cancellationToken)).TryGetValue(document.ProjectId, out var days)
            ? days
            : (int?)null;
        var history = await reviews.ListVerificationsAsync(document.Id, ReviewLimits.History, cancellationToken);
        var people = await PeopleAsync(history.Select(v => (Guid?)v.UserId).Append(row?.OwnerUserId).Append(row?.VerifiedByUserId), cancellationToken);
        var (effective, source) = DocumentReview.EffectiveInterval(row?.IntervalDays, projectDays);
        return new DocumentReviewDetailView(
            document.Id,
            row is null ? null : View(document, row, projectDays, people, time.GetUtcNow().UtcDateTime),
            row?.IntervalDays,
            projectDays,
            effective,
            source,
            history.Select(v => new VerificationView(v.Id, people.GetValueOrDefault(v.UserId) ?? UserRef.Unknown(v.UserId), v.Note, v.VerifiedAt)).ToList(),
            await jobs.GetLatestAsync(JobKind.CheckDocument, document.Id, cancellationToken) is { Status: UpdateJobStatus.Done } check ? check.CompletedAtUtc : null,
            canVerify,
            canAssign);
    }

    /// <summary>A reviewed document's view at <paramref name="now"/>; null when it isn't reviewed.</summary>
    public static DocumentReviewView? View(
        Document document, DocumentReview row, int? projectDays, IReadOnlyDictionary<Guid, UserRef> people, DateTime now)
    {
        var (days, source) = DocumentReview.EffectiveInterval(row.IntervalDays, projectDays);
        if (row.StatusAt(now, days) is not { } status)
            return null;
        return new DocumentReviewView(
            status.State,
            status.DueAt,
            row.OwnerUserId is { } owner ? people.GetValueOrDefault(owner) ?? UserRef.Unknown(owner) : null,
            days,
            source,
            row.VerifiedAt,
            row.VerifiedByUserId is { } by ? people.GetValueOrDefault(by) ?? UserRef.Unknown(by) : null,
            row.VerifiedAt is { } verified && document.LastEditedAt is { } edited && edited > verified);
    }

    private async Task<IReadOnlyDictionary<Guid, UserRef>> PeopleAsync(IEnumerable<Guid?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.OfType<Guid>().Distinct().ToList();
        if (wanted.Count == 0)
            return new Dictionary<Guid, UserRef>();
        return (await users.GetByIdsAsync(wanted, cancellationToken)).ToDictionary(u => u.Id, UserRef.From);
    }
}

/// <summary>How much a review answer holds.</summary>
public static class ReviewLimits
{
    /// <summary>The verifications a document's review lists, newest first.</summary>
    public const int History = 50;
}
