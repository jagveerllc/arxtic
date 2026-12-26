using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Pipeline;

/// <summary>
/// <c>section_deletion_ledger</c> (CONTRACTS C25.3). Every write is one statement, so a review deleting a ledger and a
/// run adding to it never lose each other's write: the add finds no row and does nothing.
/// </summary>
public sealed class SectionDeletionLedgerRepository(PipelineDbContext db) : ISectionDeletionLedgerRepository
{
    public Task<SectionDeletionLedger?> GetAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        db.DeletionLedgers.AsNoTracking().FirstOrDefaultAsync(l => l.SectionId == sectionId, cancellationToken);

    public async Task StartAsync(Guid sectionId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var baseline = Math.Max(0, baselineWords);
        var deleted = Math.Max(0, deletedWords);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO section_deletion_ledger (section_id, baseline_words, deleted_words, since, updated_at)
            VALUES ({sectionId}, {baseline}, {deleted}, {at}, {at})
            ON CONFLICT (section_id) DO UPDATE
              SET baseline_words = EXCLUDED.baseline_words, deleted_words = EXCLUDED.deleted_words,
                  since = EXCLUDED.since, updated_at = EXCLUDED.updated_at
            """, cancellationToken);
    }

    public async Task AddDeletedAsync(Guid sectionId, int removedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        if (removedWords <= 0)
            return;
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        await db.DeletionLedgers.Where(l => l.SectionId == sectionId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(l => l.DeletedWords, l => l.DeletedWords + removedWords)
                .SetProperty(l => l.UpdatedAt, at), cancellationToken);
    }

    public async Task ResetAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        if (sectionIds.Count == 0)
            return;
        var ids = sectionIds.Distinct().ToList();
        await db.DeletionLedgers.Where(l => ids.Contains(l.SectionId)).ExecuteDeleteAsync(cancellationToken);
    }
}
