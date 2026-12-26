using Arxtic.Application.Worker;
using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Workspaces.Activity;

/// <summary>When this process last pruned the activity log. One per process (a singleton).</summary>
public sealed class WorkspaceActivityPruneClock
{
    public DateTime? LastPrunedAt { get; set; }
}

/// <summary>
/// Once an hour per worker process, deletes activity entries older than <see cref="WorkspaceActivity.Retention"/>
/// (CONTRACTS C50.4), in batches, at most <see cref="MaxBatches"/> a run. Several workers each pruning is harmless.
/// </summary>
public sealed class WorkspaceActivityPruneSweep(
    IWorkspaceActivityRepository activity,
    WorkspaceActivityPruneClock clock,
    TimeProvider time,
    ILogger<WorkspaceActivityPruneSweep> logger) : IScheduledSweep
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public const int BatchSize = 2000;
    public const int MaxBatches = 25;

    public string Name => "activity log pruning";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (clock.LastPrunedAt is { } last && now - last < Interval)
            return;
        // Recorded first: a failing prune waits an interval rather than running every sweep.
        clock.LastPrunedAt = now;
        var cutoff = now - WorkspaceActivity.Retention;
        var pruned = 0;
        for (var batch = 0; batch < MaxBatches; batch++)
        {
            var deleted = await activity.PruneAsync(cutoff, BatchSize, cancellationToken);
            pruned += deleted;
            if (deleted < BatchSize)
                break;
        }
        if (pruned > 0)
            logger.LogInformation("Pruned {Count} activity log entries", pruned);
    }
}
