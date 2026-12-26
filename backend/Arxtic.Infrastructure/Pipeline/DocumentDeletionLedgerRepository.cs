using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Pipeline;

/// <summary>
/// <c>document_deletion_ledger</c> (CONTRACTS C25.3, C26.3). As for sections, every write is one statement, so a review
/// deleting a ledger and a direct change adding to it never lose each other's write.
/// </summary>
public sealed class DocumentDeletionLedgerRepository(PipelineDbContext db) : IDocumentDeletionLedgerRepository
{
    public Task<DocumentDeletionLedger?> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        db.DocumentDeletionLedgers.AsNoTracking().FirstOrDefaultAsync(l => l.DocumentId == documentId, cancellationToken);

    public async Task StartAsync(Guid documentId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var baseline = Math.Max(0, baselineWords);
        var deleted = Math.Max(0, deletedWords);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO document_deletion_ledger (document_id, baseline_words, deleted_words, since, updated_at)
            VALUES ({documentId}, {baseline}, {deleted}, {at}, {at})
            ON CONFLICT (document_id) DO UPDATE
              SET baseline_words = EXCLUDED.baseline_words, deleted_words = EXCLUDED.deleted_words,
                  since = EXCLUDED.since, updated_at = EXCLUDED.updated_at
            """, cancellationToken);
    }

    public async Task AddDeletedAsync(Guid documentId, int removedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        if (removedWords <= 0)
            return;
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        await db.DocumentDeletionLedgers.Where(l => l.DocumentId == documentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(l => l.DeletedWords, l => l.DeletedWords + removedWords)
                .SetProperty(l => l.UpdatedAt, at), cancellationToken);
    }

    public async Task ResetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.DocumentDeletionLedgers.Where(l => l.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
}
