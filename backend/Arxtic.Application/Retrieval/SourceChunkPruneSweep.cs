using Arxtic.Application.Worker;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Retrieval;

/// <summary>When this process last pruned chunks. One per process (a singleton).</summary>
public sealed class SourceChunkPruneClock
{
    public DateTime? LastPrunedAt { get; set; }
}

/// <summary>
/// Once a day per worker process, deletes the chunks and embeddings of snapshots that are gone (C43.2): pruned by the
/// daily snapshot pruning, or deleted with their source. Chunks have no foreign key to snapshots, which live in
/// another context. Several workers each pruning is harmless.
/// </summary>
public sealed class SourceChunkPruneSweep(
    ISourceChunkStore store,
    SourceChunkPruneClock clock,
    TimeProvider time,
    ILogger<SourceChunkPruneSweep> logger) : IScheduledSweep
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => "retrieval chunk pruning";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (clock.LastPrunedAt is { } last && now - last < Interval)
            return;
        // Recorded first: a failing prune waits a day rather than running every sweep.
        clock.LastPrunedAt = now;
        try
        {
            var deleted = await store.PruneAsync(cancellationToken);
            if (deleted > 0)
                logger.LogInformation("Pruned {Count} retrieval chunks of snapshots that are gone", deleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Pruning retrieval chunks failed");
        }
    }
}
