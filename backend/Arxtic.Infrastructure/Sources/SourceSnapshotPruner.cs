using Arxtic.Application.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Sources;

/// <summary>
/// Deletes a source's snapshots that are older than <c>Sources:SnapshotRetentionDays</c>, or beyond its newest
/// <c>Sources:SnapshotMaxPerSource</c>, except its latest <see cref="KeepLatest"/> and its latest succeeded one (its
/// current content, which the next check diffs against). Citations copy their quote, URL and fetch time, so pruning
/// never breaks them.
/// </summary>
public sealed class SourceSnapshotPruner : ISourceSnapshotPruner
{
    public const int KeepLatest = 20;

    private readonly SourcesDbContext _dbContext;
    private readonly SourcesOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SourceSnapshotPruner> _logger;

    public SourceSnapshotPruner(
        SourcesDbContext dbContext, IOptions<SourcesOptions> options, TimeProvider time, ILogger<SourceSnapshotPruner> logger)
    {
        _dbContext = dbContext;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-_options.SnapshotRetentionDays);
        var max = Math.Max(_options.SnapshotMaxPerSource, KeepLatest);

        // One pass: rank each source's snapshots newest first, overall and among succeeded ones.
        var deleted = await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            WITH ranked AS (
                SELECT id, fetched_at, status,
                       row_number() OVER (PARTITION BY source_id ORDER BY fetched_at DESC, id) AS position,
                       row_number() OVER (PARTITION BY source_id, status ORDER BY fetched_at DESC, id) AS position_in_status
                FROM source_snapshots)
            DELETE FROM source_snapshots AS s
            USING ranked AS r
            WHERE s.id = r.id
              AND r.position > {KeepLatest}
              AND NOT (r.status = 'Succeeded' AND r.position_in_status = 1)
              AND (r.fetched_at < {cutoff} OR r.position > {max})
            """, ct);

        if (deleted > 0)
            _logger.LogInformation("Pruned {Count} source snapshots (older than {Cutoff:O}, or past {Max} per source)", deleted, cutoff, max);
        return deleted;
    }
}
