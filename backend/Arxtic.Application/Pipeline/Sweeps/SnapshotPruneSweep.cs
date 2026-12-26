using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Sources;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Sweeps;

/// <summary>When this process last pruned. One per process (a singleton).</summary>
public sealed class SnapshotPruneClock
{
    public DateTime? LastPrunedAt { get; set; }
}

/// <summary>
/// Once a day per worker process (the first time soon after it starts), prunes old source snapshots (CONTRACTS C10
/// retention), and finished jobs and section runs older than <see cref="JobRetention"/>, keeping the latest job of
/// each kind and target and each section's latest run, and, with <c>Documents:VersionRetentionDays</c>, old unnamed
/// document versions past each document's latest <c>Documents:VersionsKeptPerDocument</c>. Several workers each pruning
/// is harmless.
/// </summary>
public sealed class SnapshotPruneSweep(
    ISourceSnapshotPruner pruner,
    IUpdateJobRepository jobs,
    ISectionRunRepository runs,
    IDocumentVersionRepository versions,
    IOptions<DocumentsOptions> documents,
    SnapshotPruneClock clock,
    TimeProvider time,
    ILogger<SnapshotPruneSweep> logger) : IScheduledSweep
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    public static readonly TimeSpan JobRetention = TimeSpan.FromDays(30);

    public string Name => "daily pruning";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (clock.LastPrunedAt is { } last && now - last < Interval)
            return;
        // Recorded first: a failing prune waits a day rather than running every sweep.
        clock.LastPrunedAt = now;
        await PruneAsync("source snapshots", () => pruner.PruneAsync(cancellationToken));
        await PruneAsync("finished jobs", () => jobs.PruneFinishedAsync(now - JobRetention, cancellationToken));
        await PruneAsync("section runs", () => runs.PruneAsync(now - JobRetention, cancellationToken));
        if (documents.Value.VersionRetentionDays is { } days)
            await PruneAsync("document versions",
                () => versions.PruneAsync(now.AddDays(-days), documents.Value.VersionsKeptPerDocument, cancellationToken));
    }

    private async Task PruneAsync(string what, Func<Task<int>> prune)
    {
        try
        {
            logger.LogInformation("Pruned {Count} {What}", await prune(), what);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Pruning {What} failed", what);
        }
    }
}
