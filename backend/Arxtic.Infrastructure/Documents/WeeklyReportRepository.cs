using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary><c>weekly_reports</c> (CONTRACTS C12.4).</summary>
public sealed class WeeklyReportRepository(DocumentsDbContext db) : IWeeklyReportRepository
{
    public Task<WeeklyReport?> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        db.WeeklyReports.FirstOrDefaultAsync(r => r.DocumentId == documentId, cancellationToken);

    public void Add(WeeklyReport report) => db.WeeklyReports.Add(report);

    public void Remove(WeeklyReport report) => db.WeeklyReports.Remove(report);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);

    public async Task<IReadOnlyList<WeeklyReport>> ListDueAsync(DateTime now, int limit, CancellationToken cancellationToken = default) =>
        await db.WeeklyReports.AsNoTracking().Where(r => r.NextAt <= now).OrderBy(r => r.NextAt).Take(limit).ToListAsync(cancellationToken);

    public async Task<bool> TryMoveAsync(Guid documentId, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        await db.WeeklyReports.Where(r => r.DocumentId == documentId && r.NextAt == from)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.NextAt, to), cancellationToken) == 1;

    public Task SetToldAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default) =>
        db.WeeklyReports.Where(r => r.DocumentId == documentId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ToldVersionId, versionId), cancellationToken);
}
