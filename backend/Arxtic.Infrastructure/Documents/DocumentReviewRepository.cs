using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// Document reviews (CONTRACTS C12.2): <c>document_reviews</c>, <c>document_verifications</c> and
/// <c>project_review_settings</c>. The sweep's scan works out each review's due date in SQL, the same way
/// <see cref="DocumentReview.DueAt"/> does (a day is 24 hours, whatever the session's time zone).
/// </summary>
public sealed class DocumentReviewRepository(DocumentsDbContext db) : IDocumentReviewRepository
{
    public Task<DocumentReview?> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        db.Reviews.FirstOrDefaultAsync(r => r.DocumentId == documentId, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, DocumentReview>> GetManyAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
            return new Dictionary<Guid, DocumentReview>();
        var ids = documentIds.Distinct().ToArray();
        return await db.Reviews.AsNoTracking().Where(r => ids.Contains(r.DocumentId)).ToDictionaryAsync(r => r.DocumentId, cancellationToken);
    }

    public async Task AddAsync(DocumentReview review, CancellationToken cancellationToken = default) =>
        await db.Reviews.AddAsync(review, cancellationToken);

    public async Task AddVerificationAsync(DocumentVerification verification, CancellationToken cancellationToken = default) =>
        await db.Verifications.AddAsync(verification, cancellationToken);

    public async Task<IReadOnlyList<DocumentVerification>> ListVerificationsAsync(
        Guid documentId, int limit, CancellationToken cancellationToken = default) =>
        await db.Verifications.AsNoTracking()
            .Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.VerifiedAt).ThenBy(v => v.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public Task<ProjectReviewSettings?> GetProjectSettingsAsync(Guid projectId, CancellationToken cancellationToken = default) =>
        db.ProjectReviewSettings.FirstOrDefaultAsync(p => p.ProjectId == projectId, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> GetProjectIntervalsAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default)
    {
        if (projectIds.Count == 0)
            return new Dictionary<Guid, int>();
        var ids = projectIds.Distinct().ToArray();
        return await db.ProjectReviewSettings.AsNoTracking()
            .Where(p => ids.Contains(p.ProjectId) && p.IntervalDays != null)
            .ToDictionaryAsync(p => p.ProjectId, p => p.IntervalDays!.Value, cancellationToken);
    }

    public async Task AddProjectSettingsAsync(ProjectReviewSettings settings, CancellationToken cancellationToken = default) =>
        await db.ProjectReviewSettings.AddAsync(settings, cancellationToken);

    public async Task<IReadOnlyList<Guid>> ListOwnedAsync(Guid workspaceId, Guid ownerUserId, CancellationToken cancellationToken = default) =>
        await db.Reviews.AsNoTracking()
            .Where(r => r.OwnerUserId == ownerUserId && r.WorkspaceId == workspaceId)
            .Select(r => r.DocumentId)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ReviewReminderCandidate>> ListRemindersDueAsync(
        DateTime now, int limit, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var overdue = DocumentReview.OverdueAfter;
        var rows = await db.Database.SqlQuery<ReminderRow>($"""
            SELECT r.document_id AS "DocumentId", p.interval_days AS "ProjectIntervalDays"
            FROM document_reviews r
            JOIN documents d ON d.id = r.document_id
            LEFT JOIN project_review_settings p ON p.project_id = d.project_id
            CROSS JOIN LATERAL (
                SELECT CASE WHEN r.verified_at IS NULL THEN r.owner_since
                    ELSE r.verified_at + make_interval(hours => 24 * COALESCE(r.interval_days, p.interval_days, {DocumentReview.DefaultIntervalDays}))
                    END AS due_at) due
            WHERE r.owner_user_id IS NOT NULL AND d.deleted_at IS NULL AND due.due_at <= {at}
              AND (r.reminded_due_at IS DISTINCT FROM due.due_at
                   OR (r.reminded_stage = 'Due' AND due.due_at + {overdue} <= {at}))
            ORDER BY due.due_at, r.document_id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return [];
        var reviews = await GetManyAsync(rows.Select(r => r.DocumentId).ToList(), cancellationToken);
        return rows.Where(r => reviews.ContainsKey(r.DocumentId))
            .Select(r => new ReviewReminderCandidate(reviews[r.DocumentId], r.ProjectIntervalDays))
            .ToList();
    }

    public async Task<IReadOnlyList<DocumentCheckCandidate>> ListChecksDueAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var (hourAgo, dayAgo, weekAgo) = (at.AddHours(-1), at.AddDays(-1), at.AddDays(-7));
        return await db.Database.SqlQuery<DocumentCheckCandidate>($"""
            SELECT DISTINCT ON (d.workspace_id) d.id AS "DocumentId", d.workspace_id AS "WorkspaceId"
            FROM project_review_settings AS p
            JOIN "Projects" AS pr ON pr."Id" = p.project_id AND pr."ArchivedAt" IS NULL
            JOIN "Workspaces" AS w ON w."Id" = p.workspace_id AND w."DeletedAtUtc" IS NULL
            JOIN documents AS d ON d.project_id = p.project_id AND d.deleted_at IS NULL
            JOIN document_projections AS t ON t.document_id = d.id AND t.word_count > 0
            JOIN LATERAL (
                SELECT max(s."LastChangedAt") AS changed_at FROM "Sources" AS s
                WHERE s."ProjectId" = p.project_id AND s."LastReadAtUtc" IS NOT NULL HAVING count(*) > 0) AS sources ON true
            LEFT JOIN LATERAL (
                SELECT j."Status" AS status, j."CompletedAtUtc" AS at FROM "UpdateJobs" AS j
                WHERE j."Kind" = 'CheckDocument' AND j."TargetId" = d.id
                ORDER BY j."CreatedAtUtc" DESC LIMIT 1) AS checked ON true
            WHERE p.weekly_checks AND COALESCE(d.last_edited_at, d.created_at) < {hourAgo}
              AND (checked.status IS NULL
                   OR (checked.status IN ('Failed', 'Canceled') AND checked.at < {dayAgo})
                   OR (checked.status = 'Done' AND checked.at < {weekAgo} AND GREATEST(d.last_edited_at, sources.changed_at) > checked.at))
              AND NOT EXISTS (
                SELECT 1 FROM suggestions AS s
                WHERE s.document_id = d.id AND s.status = 'Pending' AND s.author_kind = 'Agent' AND s.author_user_id IS NULL)
              AND NOT EXISTS (
                SELECT 1 FROM "UpdateJobs" AS j JOIN documents AS o ON o.id = j."TargetId"
                WHERE j."Kind" = 'CheckDocument' AND o.workspace_id = d.workspace_id
                  AND (j."Status" IN ('Queued', 'Running') OR j."CreatedAtUtc" > {hourAgo}))
            ORDER BY d.workspace_id, checked.at NULLS FIRST, d.id
            """).ToListAsync(cancellationToken);
    }

    public async Task<bool> TryMarkRemindedAsync(
        Guid documentId, Guid ownerUserId, DateTime dueAt, ReviewReminder reminder, CancellationToken cancellationToken = default)
    {
        var due = DateTime.SpecifyKind(dueAt, DateTimeKind.Utc);
        var overdue = reminder == ReviewReminder.Overdue;
        var updated = await db.Reviews
            .Where(r => r.DocumentId == documentId && r.OwnerUserId == ownerUserId
                && (r.RemindedDueAt == null || r.RemindedDueAt != due || (overdue && r.RemindedStage == ReviewReminder.Due)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RemindedDueAt, due)
                .SetProperty(r => r.RemindedStage, (ReviewReminder?)reminder), cancellationToken);
        return updated == 1;
    }

    /// <summary>Saves; two requests that both added a document's first review row are a conflict for the second (409).</summary>
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            foreach (var entry in ex.Entries)
                entry.State = EntityState.Detached;
            throw new ConflictException("The document's review changed while this was handled. Try again.");
        }
    }

    private sealed class ReminderRow
    {
        public Guid DocumentId { get; set; }
        public int? ProjectIntervalDays { get; set; }
    }
}
