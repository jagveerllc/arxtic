using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Arxtic.Application.Common;

/// <summary>
/// Arxtic's own spans and metrics (ActivitySource and Meter <c>Arxtic</c>), exported with the platform's when
/// <c>Telemetry:OtlpEndpoint</c> is set and free otherwise. Tags never carry content, prompts, names or URLs: only
/// kinds, providers and outcomes.
/// </summary>
public static class ArxticTelemetry
{
    public const string Name = "Arxtic";

    public static readonly ActivitySource ActivitySource = new(Name);

    public static readonly Meter Meter = new(Name);

    /// <summary>Jobs the worker finished an attempt of, by <c>arxtic.job.kind</c> and <c>arxtic.job.outcome</c>.</summary>
    public static readonly Counter<long> Jobs = Meter.CreateCounter<long>(
        "arxtic.jobs", "{job}", "Job attempts the worker finished, by kind and outcome.");

    public static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>(
        "arxtic.job.duration", "s", "How long a job attempt ran, by kind and outcome.");

    /// <summary>Source checks, by <c>arxtic.connector</c>, <c>arxtic.check.reason</c> and <c>arxtic.check.outcome</c>.</summary>
    public static readonly Counter<long> SourceChecks = Meter.CreateCounter<long>(
        "arxtic.source.checks", "{check}", "Source checks, by connector, reason and outcome.");

    public static readonly Histogram<double> SourceCheckDuration = Meter.CreateHistogram<double>(
        "arxtic.source.check.duration", "s", "How long a source check took, by connector and outcome.");

    /// <summary>The job queue's gauges, which the worker's <see cref="Worker.JobQueueGaugeService"/> keeps current.</summary>
    public static readonly Worker.JobQueueGauges JobQueue = new(Meter, TimeProvider.System);

    /// <summary>Lower-case, as metric tag values usually are.</summary>
    public static string Tag<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
