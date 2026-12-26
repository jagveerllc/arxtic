using Arxtic.Application.Worker;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Sweeps;

/// <summary>
/// Queues a <see cref="JobKind.CheckSource"/> job for every source that is due and read by an Active section in a
/// document outside the trash, in a project that isn't archived, of a workspace that isn't deleted (sources nothing
/// uses are never fetched). A source whose check is queued or running isn't queued twice, and one whose check job
/// failed waits <c>Worker:FailureBackoffMinutes</c>; both are left out of the query, so they can't crowd out others.
/// </summary>
public sealed class SourceCheckSweep(
    ILiveSectionRepository sections,
    IUpdateJobRepository jobs,
    IOptions<WorkerOptions> worker,
    TimeProvider time,
    ILogger<SourceCheckSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 200;

    public string Name => "source checks";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var due = await sections.ListSourcesDueForCheckAsync(now, now - FailureBackoff.From(worker.Value), BatchSize, cancellationToken);
        var queued = 0;
        foreach (var sourceId in due)
        {
            try
            {
                await jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, sourceId, TriggerType.Schedule, now), cancellationToken);
                queued++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't queue a check of source {SourceId}", sourceId);
            }
        }
        if (queued > 0)
            logger.LogInformation("Queued {Count} source checks", queued);
    }
}

/// <summary>How long a sweep leaves work alone after its last job failed for good.</summary>
public static class FailureBackoff
{
    public static TimeSpan From(WorkerOptions options) =>
        TimeSpan.FromMinutes(options.FailureBackoffMinutes <= 0 ? 15 : options.FailureBackoffMinutes);
}
