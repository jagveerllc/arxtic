using Arxtic.Application.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>When this process last pruned inbound messages. One per process (a singleton).</summary>
public sealed class InboundMessagePruneClock
{
    public DateTime? LastPrunedAt { get; set; }
}

/// <summary>
/// Once a day per worker process, deletes inbound messages received more than <c>Sources:SnapshotRetentionDays</c> ago,
/// and each source's past its newest <c>Sources:InboundEmail:MaxMessagesPerSource</c> (CONTRACTS C40.4). It runs
/// whether inbound email is on or not, so messages from before it was turned off still age out. Several workers each
/// pruning is harmless.
/// </summary>
public sealed class InboundMessagePruneSweep(
    IInboundEmailStore store,
    InboundMessagePruneClock clock,
    IOptions<SourcesOptions> sources,
    IOptions<InboundEmailOptions> options,
    TimeProvider time,
    ILogger<InboundMessagePruneSweep> logger) : IScheduledSweep
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => "inbound message pruning";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (clock.LastPrunedAt is { } last && now - last < Interval)
            return;
        // Recorded first: a failing prune waits a day rather than running every sweep.
        clock.LastPrunedAt = now;
        var pruned = await store.PruneAsync(now.AddDays(-sources.Value.SnapshotRetentionDays), options.Value.MaxMessagesPerSource, cancellationToken);
        if (pruned > 0)
            logger.LogInformation("Pruned {Count} inbound messages", pruned);
    }
}
