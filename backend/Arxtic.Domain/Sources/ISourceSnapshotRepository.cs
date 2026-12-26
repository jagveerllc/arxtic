namespace Arxtic.Domain.Sources;

public interface ISourceSnapshotRepository
{
    Task<SourceSnapshot?> GetByIdAsync(Guid snapshotId, CancellationToken cancellationToken = default);

    /// <summary>The source's most recent snapshot with status Succeeded: its current content.</summary>
    Task<SourceSnapshot?> GetLatestSucceededAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>The source's snapshots, newest first.</summary>
    Task<IReadOnlyList<SourceSnapshot>> ListBySourceAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default);

    Task AddAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every snapshot of the source at once (not on the next save). Deleting the source does this too,
    /// through the foreign key.
    /// </summary>
    Task DeleteBySourceAsync(Guid sourceId, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
