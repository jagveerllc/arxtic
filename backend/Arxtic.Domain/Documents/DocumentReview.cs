using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>Where a document stands with its review (CONTRACTS C12.2 <c>DocumentReview.state</c>).</summary>
public enum ReviewState
{
    /// <summary>Verified, and its next review isn't due yet.</summary>
    Verified,

    /// <summary>
    /// Its review is due: its interval has passed since it was last verified, or it has an owner and was never
    /// verified (due from when the owner was set).
    /// </summary>
    Due,

    /// <summary>Due for <see cref="DocumentReview.OverdueAfter"/> or longer.</summary>
    Overdue
}

/// <summary>Which reminder the review sweep sent its owner for one due date.</summary>
public enum ReviewReminder
{
    Due,
    Overdue
}

/// <summary>Where a document's review interval comes from.</summary>
public enum ReviewIntervalSource
{
    /// <summary>The document's own.</summary>
    Document,

    /// <summary>Its project's default.</summary>
    Project,

    /// <summary>The built-in default, <see cref="DocumentReview.DefaultIntervalDays"/>.</summary>
    Default
}

/// <summary>A document's state and due date at one time: <see cref="DocumentReview.StatusAt"/>.</summary>
public sealed record ReviewStatus(ReviewState State, DateTime DueAt);

/// <summary>
/// The human half of a document's freshness (CONTRACTS C12.2), next to the live sections that keep parts of it current:
/// an owner (a member who answers for it), how often it should be checked, and when someone last checked it and said
/// it is right (<see cref="VerifiedAt"/>; each check is also kept as a <see cref="DocumentVerification"/>). A document
/// without a row, or whose row has no owner and was never verified, isn't reviewed. The interval is the document's own,
/// else its project's default (<see cref="ProjectReviewSettings"/>), else <see cref="DefaultIntervalDays"/>.
/// </summary>
public class DocumentReview
{
    public const int MinIntervalDays = 1;
    public const int MaxIntervalDays = 730;
    public const int DefaultIntervalDays = 90;

    /// <summary>A review this long past its due date is overdue, and its owner is reminded once more.</summary>
    public static readonly TimeSpan OverdueAfter = TimeSpan.FromDays(7);

    public Guid DocumentId { get; private set; }

    /// <summary>The document's workspace, for erasing a workspace's rows without reading its documents.</summary>
    public Guid WorkspaceId { get; private set; }

    /// <summary>The member who answers for the document and is reminded when its review is due.</summary>
    public Guid? OwnerUserId { get; private set; }

    /// <summary>When the current owner was set: a document never verified is due from then.</summary>
    public DateTime? OwnerSince { get; private set; }

    /// <summary>The document's own interval in days; null for its project's default (else the built-in one).</summary>
    public int? IntervalDays { get; private set; }

    public DateTime? VerifiedAt { get; private set; }
    public Guid? VerifiedByUserId { get; private set; }

    /// <summary>The due date the sweep's last reminder was about, and which one it was (<see cref="RemindedStage"/>).</summary>
    public DateTime? RemindedDueAt { get; private set; }

    public ReviewReminder? RemindedStage { get; private set; }

    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private DocumentReview() { } // For EF Core

    public DocumentReview(Guid documentId, Guid workspaceId, DateTime now)
    {
        if (documentId == Guid.Empty || workspaceId == Guid.Empty)
            throw new RuleException(400, "The document and its workspace are required");
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Whether a document is reviewed at all: it has an owner, or someone verified it.</summary>
    public bool IsReviewed => OwnerUserId is not null || VerifiedAt is not null;

    public static bool IsValidInterval(int days) => days is >= MinIntervalDays and <= MaxIntervalDays;

    /// <summary>The interval that applies, and where it comes from: the document's own, its project's, the built-in one.</summary>
    public static (int Days, ReviewIntervalSource Source) EffectiveInterval(int? documentDays, int? projectDays) =>
        documentDays is { } own ? (own, ReviewIntervalSource.Document)
        : projectDays is { } project ? (project, ReviewIntervalSource.Project)
        : (DefaultIntervalDays, ReviewIntervalSource.Default);

    /// <summary>
    /// Sets the owner (null: nobody, so nobody is reminded) and the document's own interval (null: the project's
    /// default). A new owner starts afresh: a document never verified is due from now, and they are reminded even
    /// about a due date the previous owner was.
    /// </summary>
    public void Assign(Guid? ownerUserId, int? intervalDays, DateTime now)
    {
        if (ownerUserId == Guid.Empty)
            throw new ArgumentException("An owner is a user", nameof(ownerUserId));
        if (intervalDays is { } days && !IsValidInterval(days))
            throw new RuleException(400, $"A review interval is {MinIntervalDays} to {MaxIntervalDays} days");
        if (ownerUserId != OwnerUserId)
        {
            OwnerUserId = ownerUserId;
            OwnerSince = ownerUserId is null ? null : now;
            ForgetReminder();
        }
        IntervalDays = intervalDays;
        UpdatedAt = now;
    }

    /// <summary>
    /// <paramref name="userId"/> checked the document and says it is right, now: the next review is due an interval
    /// from now. The check is kept in the history.
    /// </summary>
    public DocumentVerification Verify(Guid userId, string? note, DateTime now)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("Someone verifies", nameof(userId));
        var verification = new DocumentVerification(DocumentId, WorkspaceId, userId, note, now);
        VerifiedAt = now;
        VerifiedByUserId = userId;
        ForgetReminder();
        UpdatedAt = now;
        return verification;
    }

    /// <summary>When the review falls due with an interval of <paramref name="intervalDays"/>; null when it isn't reviewed.</summary>
    public DateTime? DueAt(int intervalDays) =>
        VerifiedAt is { } verified ? verified.AddDays(intervalDays) : OwnerUserId is not null ? OwnerSince : null;

    /// <summary>The state at <paramref name="now"/> with an interval of <paramref name="intervalDays"/>; null when it isn't reviewed.</summary>
    public ReviewStatus? StatusAt(DateTime now, int intervalDays) => DueAt(intervalDays) is { } due
        ? new ReviewStatus(now < due ? ReviewState.Verified : now < due + OverdueAfter ? ReviewState.Due : ReviewState.Overdue, due)
        : null;

    /// <summary>
    /// The reminder the owner should get now, if any: once when the review falls due and once more when it is overdue,
    /// for each due date. Null without an owner, before the due date, or when that reminder went out.
    /// </summary>
    public (ReviewReminder Reminder, DateTime DueAt)? ReminderDue(DateTime now, int intervalDays)
    {
        if (OwnerUserId is null || StatusAt(now, intervalDays) is not { State: not ReviewState.Verified } status)
            return null;
        var reminder = status.State == ReviewState.Overdue ? ReviewReminder.Overdue : ReviewReminder.Due;
        if (RemindedDueAt == status.DueAt && (RemindedStage == reminder || RemindedStage == ReviewReminder.Overdue))
            return null;
        return (reminder, status.DueAt);
    }

    private void ForgetReminder()
    {
        RemindedDueAt = null;
        RemindedStage = null;
    }
}

/// <summary>One time someone verified a document (CONTRACTS C12.2 <c>Verification</c>), with what they noted.</summary>
public class DocumentVerification
{
    public const int MaxNoteLength = 500;

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }

    /// <summary>Who verified; kept when they leave or their account is erased (shown as an unknown user), like a document's creator.</summary>
    public Guid UserId { get; private set; }

    public string? Note { get; private set; }
    public DateTime VerifiedAt { get; private set; }

    private DocumentVerification() { } // For EF Core

    public DocumentVerification(Guid documentId, Guid workspaceId, Guid userId, string? note, DateTime verifiedAt)
    {
        if (documentId == Guid.Empty || workspaceId == Guid.Empty || userId == Guid.Empty)
            throw new RuleException(400, "The document, its workspace and who verified it are required");
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note is not null && note.Length > MaxNoteLength)
            throw new RuleException(400, $"A note is {MaxNoteLength} characters or less");
        Id = Guid.NewGuid();
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        UserId = userId;
        Note = note;
        VerifiedAt = verifiedAt;
    }
}

/// <summary>
/// A project's review settings: the interval its documents without their own use (CONTRACTS C12.2), and whether they are
/// checked against its sources every week (C12.3).
/// </summary>
public class ProjectReviewSettings
{
    public Guid ProjectId { get; private set; }
    public Guid WorkspaceId { get; private set; }

    /// <summary>The default interval in days; null for the built-in one.</summary>
    public int? IntervalDays { get; private set; }

    public bool WeeklyChecks { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    private ProjectReviewSettings() { } // For EF Core

    public ProjectReviewSettings(Guid projectId, Guid workspaceId, DateTime now)
    {
        if (projectId == Guid.Empty || workspaceId == Guid.Empty)
            throw new RuleException(400, "The project and its workspace are required");
        ProjectId = projectId;
        WorkspaceId = workspaceId;
        UpdatedAt = now;
    }

    public void Set(int? intervalDays, bool weeklyChecks, DateTime now)
    {
        if (intervalDays is { } days && !DocumentReview.IsValidInterval(days))
            throw new RuleException(400, $"A review interval is {DocumentReview.MinIntervalDays} to {DocumentReview.MaxIntervalDays} days");
        IntervalDays = intervalDays;
        WeeklyChecks = weeklyChecks;
        UpdatedAt = now;
    }
}

/// <summary>A reviewed document the sweep may have to remind its owner about (<see cref="IDocumentReviewRepository.ListRemindersDueAsync"/>).</summary>
public sealed record ReviewReminderCandidate(DocumentReview Review, int? ProjectIntervalDays);

/// <summary>A document to check against its project's sources (<see cref="IDocumentReviewRepository.ListChecksDueAsync"/>).</summary>
public sealed record DocumentCheckCandidate(Guid DocumentId, Guid WorkspaceId);

public interface IDocumentReviewRepository
{
    /// <summary>The document's review row, tracked; null when it has none.</summary>
    Task<DocumentReview?> GetAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The review rows of these documents (those with one), untracked.</summary>
    Task<IReadOnlyDictionary<Guid, DocumentReview>> GetManyAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default);

    Task AddAsync(DocumentReview review, CancellationToken cancellationToken = default);

    Task AddVerificationAsync(DocumentVerification verification, CancellationToken cancellationToken = default);

    /// <summary>The document's verifications, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<DocumentVerification>> ListVerificationsAsync(Guid documentId, int limit, CancellationToken cancellationToken = default);

    /// <summary>The project's review settings, tracked; null when it has none.</summary>
    Task<ProjectReviewSettings?> GetProjectSettingsAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>The default intervals of these projects (those that set one).</summary>
    Task<IReadOnlyDictionary<Guid, int>> GetProjectIntervalsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default);

    Task AddProjectSettingsAsync(ProjectReviewSettings settings, CancellationToken cancellationToken = default);

    /// <summary>The ids of the documents in the workspace that <paramref name="ownerUserId"/> owns, trashed ones included.</summary>
    Task<IReadOnlyList<Guid>> ListOwnedAsync(Guid workspaceId, Guid ownerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The next document to check in each workspace that is due one (CONTRACTS C12.3): in a project with weekly checks on
    /// and a source that was read, with text nobody edited in the last hour, never checked before or changed (itself or a
    /// source) since a check a week ago or longer, and with no corrections of an earlier check still waiting. A workspace
    /// is left out for an hour after its last check, and a document for a day after a check that failed.
    /// </summary>
    Task<IReadOnlyList<DocumentCheckCandidate>> ListChecksDueAsync(DateTime now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Owned documents outside the trash whose review fell due at or before <paramref name="now"/> with a reminder
    /// still to send (<see cref="DocumentReview.ReminderDue"/>, which the caller checks again), soonest due first, at
    /// most <paramref name="limit"/>; untracked.
    /// </summary>
    Task<IReadOnlyList<ReviewReminderCandidate>> ListRemindersDueAsync(DateTime now, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that <paramref name="reminder"/> about <paramref name="dueAt"/> went to <paramref name="ownerUserId"/>,
    /// unless it (or the overdue one) already did or the owner changed meanwhile: false then, and the caller sends
    /// nothing. Another worker's sweep is told the same, so each reminder goes once.
    /// </summary>
    Task<bool> TryMarkRemindedAsync(
        Guid documentId, Guid ownerUserId, DateTime dueAt, ReviewReminder reminder, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
