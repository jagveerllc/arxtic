using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Documents;

public sealed class DocumentRepository(DocumentsDbContext db, ILogger<DocumentRepository> logger) : IDocumentRepository
{
    public Task<Document?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Documents.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

    public async Task<Guid?> ClaimPurgeDueAsync(
        DateTime now, DateTime trashedBefore, DateTime claimedBefore, CancellationToken cancellationToken = default)
    {
        // Mirror Document.BeginPurge. Commit before remote cleanup so a crashed worker leaves a reclaimable lease.
        var claimed = await db.Database.SqlQuery<Guid>($"""
            WITH due AS (
                SELECT id FROM documents
                 WHERE deleted_at IS NOT NULL
                   AND ((purging AND updated_at < {claimedBefore}) OR (NOT purging AND deleted_at < {trashedBefore}))
                 ORDER BY updated_at, id
                 LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE documents AS d SET purging = true, updated_at = {now}
              FROM due WHERE d.id = due.id
            RETURNING d.id AS "Value"
            """).ToListAsync(cancellationToken);
        return claimed.Count == 0 ? null : claimed[0];
    }

    public async Task<IReadOnlyList<Document>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return [];
        var list = ids.Distinct().ToList();
        return await db.Documents.AsNoTracking().Where(d => list.Contains(d.Id)).ToListAsync(cancellationToken);
    }

    /// <summary>Most recently edited first: COALESCE(last_edited_at, updated_at) (CONTRACTS C12).</summary>
    private static readonly ListOrder<Document> LastEdited =
        ListOrder<Document>.ByDescending(d => d.LastEditedAt ?? d.UpdatedAt).ThenBy(d => d.Id);

    public async Task<IReadOnlyList<Document>> ListAsync(DocumentListQuery query, CancellationToken cancellationToken = default)
    {
        IQueryable<Document> ordered = Matching(query).OrderByDescending(d => d.LastEditedAt ?? d.UpdatedAt).ThenBy(d => d.Id);
        if (query.Limit is { } limit)
            ordered = ordered.Take(limit);
        return await ordered.ToListAsync(cancellationToken);
    }

    public Task<ListPage<Document>> ListPageAsync(
        DocumentListQuery query, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
        LastEdited.PageAsync(Matching(query), cursor, limit, cancellationToken);

    private IQueryable<Document> Matching(DocumentListQuery query)
    {
        var documents = db.Documents.AsNoTracking().Where(d => d.WorkspaceId == query.WorkspaceId);
        documents = query.Trashed ? documents.Where(d => d.DeletedAt != null) : documents.Where(d => d.DeletedAt == null);
        if (query.ProjectId is { } projectId)
            documents = documents.Where(d => d.ProjectId == projectId);
        if (query.Ids is { } ids)
        {
            var wanted = ids.Distinct().ToArray();
            documents = documents.Where(d => wanted.Contains(d.Id));
        }
        if (query.Hidden.Count > 0)
        {
            var hidden = query.Hidden.ToArray();
            documents = documents.Where(d => !hidden.Contains(d.Id));
        }
        if (!string.IsNullOrWhiteSpace(query.TitleContains))
        {
            var pattern = $"%{EscapeLike(query.TitleContains.Trim())}%";
            documents = documents.Where(d => EF.Functions.ILike(d.Title, pattern, @"\"));
        }
        return documents;
    }

    public async Task<IReadOnlyDictionary<Guid, DocumentContentSummary>> GetContentSummariesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
            return new Dictionary<Guid, DocumentContentSummary>();

        var ids = documentIds.Distinct().ToList();
        return await db.Projections.AsNoTracking()
            .Where(p => ids.Contains(p.DocumentId))
            .Select(p => new DocumentContentSummary(p.DocumentId, p.SectionIds.Length, p.WordCount))
            .ToDictionaryAsync(s => s.DocumentId, cancellationToken);
    }

    public async Task<Projection?> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var json = await db.Projections.AsNoTracking()
            .Where(p => p.DocumentId == documentId)
            .Select(p => p.ProjectionJson)
            .FirstOrDefaultAsync(cancellationToken);
        return json is null ? null : Projection.Parse(json).LogSkipped(logger, documentId);
    }

    public Task<string?> GetStateHashAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        db.Projections.AsNoTracking().Where(p => p.DocumentId == documentId).Select(p => p.StateHash).FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(Document document, CancellationToken cancellationToken = default) =>
        await db.Documents.AddAsync(document, cancellationToken);

    public Task DeleteAsync(Document document, CancellationToken cancellationToken = default)
    {
        // The database deletes the state, projection, versions and files (ON DELETE CASCADE).
        db.Documents.Remove(document);
        return Task.CompletedTask;
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => e.Entity is Document))
        {
            throw new Application.Common.ConflictException("This document changed. Refresh the trash before retrying.");
        }
    }

    public Task UpdateHeaderAsync(Document document, Action edit, CancellationToken cancellationToken = default)
    {
        var restricted = document.Restricted;
        var commitAttempted = false;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // A dropped connection can lose the acknowledgement of a successful commit. Verify the result
            // instead of replaying the edit against a possibly newer title, brief or project.
            if (commitAttempted)
            {
                if (!await db.Documents.AnyAsync(d => d.Id == document.Id && d.Restricted == restricted && d.DeletedAt == null
                        && d.ProjectId == document.ProjectId && d.Title == document.Title && d.Brief == document.Brief, cancellationToken))
                    throw new Application.Common.ConflictException("Couldn't confirm this save. Refresh before retrying.");
                return;
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // The access check tracked an earlier copy. Re-read it under the lock before checking the previous fields.
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM documents WHERE id = {document.Id} FOR UPDATE", cancellationToken);
            var entry = db.Entry(document);
            await entry.ReloadAsync(cancellationToken);
            if (entry.State == EntityState.Detached || document.Restricted != restricted)
                throw new Application.Common.ConflictException("This document changed. Refresh before retrying.");
            edit();
            await SaveChangesAsync(cancellationToken);
            commitAttempted = true;
            await transaction.CommitAsync(cancellationToken);
        });
    }

    private static string EscapeLike(string text) =>
        text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
