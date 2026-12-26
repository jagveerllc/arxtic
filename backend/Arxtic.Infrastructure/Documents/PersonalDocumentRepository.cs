using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// <see cref="IPersonalDocumentRepository"/> over <c>document_stars</c> and <c>document_visits</c> (CONTRACTS C12.1).
/// Writes are single statements, so two tabs starring or opening the same document at once can't fail each other.
/// </summary>
public sealed class PersonalDocumentRepository(DocumentsDbContext db) : IPersonalDocumentRepository
{
    public async Task<bool> StarAsync(DocumentStar star, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO document_stars (user_id, document_id, workspace_id, starred_at)
            VALUES ({star.UserId}, {star.DocumentId}, {star.WorkspaceId}, {Utc(star.StarredAt)})
            ON CONFLICT (user_id, document_id) DO NOTHING
            """, cancellationToken) == 1;

    public async Task<bool> UnstarAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default) =>
        await db.Stars.Where(s => s.UserId == userId && s.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken) > 0;

    public Task<int> CountStarsAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
        db.Stars.CountAsync(s => s.UserId == userId && s.WorkspaceId == workspaceId, cancellationToken);

    public async Task<DateTime?> StarredAtAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default)
    {
        var at = await db.Stars.AsNoTracking()
            .Where(s => s.UserId == userId && s.DocumentId == documentId)
            .Select(s => (DateTime?)s.StarredAt)
            .FirstOrDefaultAsync(cancellationToken);
        return at is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }

    public async Task<IReadOnlyList<Document>> ListStarredAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default) =>
        await db.Stars.AsNoTracking()
            .Where(s => s.UserId == userId && s.WorkspaceId == workspaceId && !hidden.Contains(s.DocumentId))
            .Join(db.Documents.AsNoTracking().Where(d => d.DeletedAt == null), s => s.DocumentId, d => d.Id, (s, d) => new { s.StarredAt, Document = d })
            .OrderByDescending(x => x.StarredAt)
            .ThenBy(x => x.Document.Id)
            .Take(limit)
            .Select(x => x.Document)
            .ToListAsync(cancellationToken);

    public async Task RecordVisitAsync(DocumentVisit visit, CancellationToken cancellationToken = default)
    {
        var at = Utc(visit.VisitedAt);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO document_visits (user_id, document_id, workspace_id, visited_at)
            VALUES ({visit.UserId}, {visit.DocumentId}, {visit.WorkspaceId}, {at})
            ON CONFLICT (user_id, document_id) DO UPDATE SET visited_at = GREATEST(document_visits.visited_at, excluded.visited_at)
            """, cancellationToken);
        // Only the latest few per person and workspace are ever listed: the rest go (C12.1).
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM document_visits AS v
            WHERE v.user_id = {visit.UserId} AND v.workspace_id = {visit.WorkspaceId}
              AND v.document_id NOT IN (
                SELECT k.document_id FROM document_visits AS k
                WHERE k.user_id = {visit.UserId} AND k.workspace_id = {visit.WorkspaceId}
                ORDER BY k.visited_at DESC, k.document_id
                LIMIT {DocumentVisit.KeptPerWorkspace})
            """, cancellationToken);
    }

    public async Task<IReadOnlyList<Document>> ListRecentAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default) =>
        await db.Visits.AsNoTracking()
            .Where(v => v.UserId == userId && v.WorkspaceId == workspaceId && !hidden.Contains(v.DocumentId))
            .Join(db.Documents.AsNoTracking().Where(d => d.DeletedAt == null), v => v.DocumentId, d => d.Id, (v, d) => new { v.VisitedAt, Document = d })
            .OrderByDescending(x => x.VisitedAt)
            .ThenBy(x => x.Document.Id)
            .Take(limit)
            .Select(x => x.Document)
            .ToListAsync(cancellationToken);

    public async Task<int> DeleteForUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await db.Stars.Where(s => s.UserId == userId).ExecuteDeleteAsync(cancellationToken)
        + await db.Visits.Where(v => v.UserId == userId).ExecuteDeleteAsync(cancellationToken);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
