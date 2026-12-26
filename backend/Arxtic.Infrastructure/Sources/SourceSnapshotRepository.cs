using Arxtic.Domain.Sources;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Sources;

public class SourceSnapshotRepository : ISourceSnapshotRepository
{
    private readonly SourcesDbContext _dbContext;

    public SourceSnapshotRepository(SourcesDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<SourceSnapshot?> GetByIdAsync(Guid snapshotId, CancellationToken cancellationToken = default) =>
        _dbContext.SourceSnapshots.FirstOrDefaultAsync(x => x.Id == snapshotId, cancellationToken);

    public Task<SourceSnapshot?> GetLatestSucceededAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _dbContext.SourceSnapshots
            .Where(x => x.SourceId == sourceId && x.Status == SourceSnapshotStatus.Succeeded)
            .OrderByDescending(x => x.FetchedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<SourceSnapshot>> ListBySourceAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default) =>
        await _dbContext.SourceSnapshots
            .AsNoTracking()
            .Where(x => x.SourceId == sourceId)
            .OrderByDescending(x => x.FetchedAtUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task AddAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default) =>
        await _dbContext.SourceSnapshots.AddAsync(snapshot, cancellationToken);

    public Task DeleteBySourceAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _dbContext.SourceSnapshots.Where(x => x.SourceId == sourceId).ExecuteDeleteAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) =>
        _dbContext.SaveChangesAsync(cancellationToken);
}
