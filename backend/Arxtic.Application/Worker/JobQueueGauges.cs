using System.Diagnostics.Metrics;
using Arxtic.Application.Common;
using Arxtic.Domain.Pipeline;

namespace Arxtic.Application.Worker;

/// <summary>
/// The job queue's gauges on <see cref="ArxticTelemetry.Meter"/>: <c>arxtic.job.queue.size</c> (jobs by kind and
/// state: <c>due</c>, <c>scheduled</c>, <c>running</c>) and <c>arxtic.job.queue.oldest_wait</c> (how long the
/// longest-waiting due job of each kind has been due). They report the last count <see cref="JobQueueGaugeService"/>
/// made, never a query of their own: the exporter's collection doesn't touch the database. A count older than
/// <see cref="MaxAge"/> isn't reported, so a worker that can't reach its database shows a gap, not a stale queue.
/// </summary>
public sealed class JobQueueGauges
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private static readonly JobKind[] Kinds = Enum.GetValues<JobKind>();

    private readonly TimeProvider _clock;
    private volatile Count? _count;

    public JobQueueGauges(Meter meter, TimeProvider clock)
    {
        _clock = clock;
        meter.CreateObservableUpDownCounter("arxtic.job.queue.size", ObserveSize, "{job}",
            "Jobs queued and running, by kind and state (due: a worker may claim it now; scheduled: waiting for a retry, a postponement or its time; running).");
        meter.CreateObservableGauge("arxtic.job.queue.oldest_wait", ObserveWait, "s",
            "How long the longest-waiting due job of each kind has been due (0 when none is).");
    }

    /// <summary>Keeps a count of the queue, made at <paramref name="countedAtUtc"/>.</summary>
    public void Update(IReadOnlyList<JobQueueCount> counts, DateTime countedAtUtc) =>
        _count = new Count(counts, countedAtUtc, _clock.GetTimestamp());

    /// <summary>Forgets the last count: nothing is reported until the next one.</summary>
    public void Clear() => _count = null;

    private IEnumerable<Measurement<long>> ObserveSize()
    {
        if (Current() is not { } count)
            yield break;
        foreach (var kind in Kinds)
        {
            var row = count.Of(kind);
            var tag = new KeyValuePair<string, object?>("arxtic.job.kind", ArxticTelemetry.Tag(kind));
            yield return new(row?.Due ?? 0, tag, new("arxtic.job.state", "due"));
            yield return new(row?.Scheduled ?? 0, tag, new("arxtic.job.state", "scheduled"));
            yield return new(row?.Running ?? 0, tag, new("arxtic.job.state", "running"));
        }
    }

    private IEnumerable<Measurement<double>> ObserveWait()
    {
        if (Current() is not { } count)
            yield break;
        foreach (var kind in Kinds)
        {
            var oldest = count.Of(kind)?.OldestDueAtUtc;
            var wait = oldest is null ? 0 : Math.Max(0, (count.CountedAtUtc - oldest.Value).TotalSeconds);
            yield return new(wait, new KeyValuePair<string, object?>("arxtic.job.kind", ArxticTelemetry.Tag(kind)));
        }
    }

    private Count? Current() => _count is { } count && _clock.GetElapsedTime(count.Timestamp) <= MaxAge ? count : null;

    private sealed record Count(IReadOnlyList<JobQueueCount> Rows, DateTime CountedAtUtc, long Timestamp)
    {
        public JobQueueCount? Of(JobKind kind) => Rows.FirstOrDefault(r => r.Kind == kind);
    }
}
