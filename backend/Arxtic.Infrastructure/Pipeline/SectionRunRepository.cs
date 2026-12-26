using Arxtic.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Pipeline;

public sealed class SectionRunRepository(PipelineDbContext db) : ISectionRunRepository
{
    public Task<SectionRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.SectionRuns.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public Task<SectionRun?> GetLatestByJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        db.SectionRuns.AsNoTracking()
            .Where(r => r.JobId == jobId)
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<SectionRun>> ListBySectionAsync(Guid sectionId, int limit, CancellationToken cancellationToken = default) =>
        await db.SectionRuns.AsNoTracking()
            .Where(r => r.SectionId == sectionId)
            .OrderByDescending(r => r.StartedAt)
            .ThenBy(r => r.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task AddAsync(SectionRun run, CancellationToken cancellationToken = default) =>
        await db.SectionRuns.AddAsync(run, cancellationToken);

    public void Remove(SectionRun run) => db.SectionRuns.Remove(run);

    public async Task<int> PruneAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.SpecifyKind(startedBeforeUtc, DateTimeKind.Utc);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM section_runs AS r
            WHERE r.completed_at IS NOT NULL AND r.started_at < {cutoff}
              AND EXISTS (
                SELECT 1 FROM section_runs AS n
                WHERE n.section_id = r.section_id AND (n.started_at, n.id) > (r.started_at, r.id))
            """, cancellationToken);
    }

    /// <summary>Deletes the sections' runs, and their deletion ledgers with them (C25.3).</summary>
    public async Task DeleteBySectionsAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        if (sectionIds.Count == 0)
            return;
        var ids = sectionIds.ToList();
        await db.SectionRuns.Where(r => ids.Contains(r.SectionId)).ExecuteDeleteAsync(cancellationToken);
        await db.DeletionLedgers.Where(l => ids.Contains(l.SectionId)).ExecuteDeleteAsync(cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
