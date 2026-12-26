using Arxtic.Application.Worker;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>When this process last pruned hook deliveries. One per process (a singleton).</summary>
public sealed class HookDeliveryPruneClock
{
    public DateTime? LastPrunedAt { get; set; }
}

/// <summary>
/// Once an hour per worker process, deletes <c>hook_deliveries</c> older than <see cref="Retention"/> (CONTRACTS C34.1):
/// a provider's replay is recognised for a day. Several workers each pruning is harmless.
/// </summary>
public sealed class HookDeliveryPruneSweep(
    ISourceHookStore hooks,
    HookDeliveryPruneClock clock,
    TimeProvider time,
    ILogger<HookDeliveryPruneSweep> logger) : IScheduledSweep
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public string Name => "hook delivery pruning";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (clock.LastPrunedAt is { } last && now - last < Interval)
            return;
        // Recorded first: a failing prune waits an interval rather than running every sweep.
        clock.LastPrunedAt = now;
        var pruned = await hooks.PruneDeliveriesAsync(now - Retention, cancellationToken);
        if (pruned > 0)
            logger.LogInformation("Pruned {Count} hook deliveries", pruned);
    }
}
