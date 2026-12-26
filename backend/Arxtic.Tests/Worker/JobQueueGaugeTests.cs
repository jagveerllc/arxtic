using System.Diagnostics.Metrics;
using Arxtic.Application.Common;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Worker;

/// <summary>
/// The job queue's gauges report the worker's last count of the queue (every kind and state, zeros included, and how
/// long the oldest due job has waited), and nothing before a count, after a failed one or once it is old.
/// </summary>
public class JobQueueGaugeTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ACount_IsReportedForEveryKindAndState_WithTheOldestDueJobsWait()
    {
        using var meter = new Meter(ArxticTelemetry.Name);
        using var metrics = new MetricsRecorder();
        var gauges = new JobQueueGauges(meter, new Clock());

        gauges.Update([new JobQueueCount(JobKind.RunSection, 4, 2, 1, Now.AddSeconds(-90))], Now);
        metrics.Collect();

        var sizes = metrics.Of("arxtic.job.queue.size");
        sizes.Should().HaveCount(Enum.GetValues<JobKind>().Length * 3, "every kind by three states");
        Size(sizes, "runsection", "due").Should().Be(4);
        Size(sizes, "runsection", "scheduled").Should().Be(2);
        Size(sizes, "runsection", "running").Should().Be(1);
        Size(sizes, "checksource", "due").Should().Be(0);
        Size(sizes, "embedsnapshot", "running").Should().Be(0);

        var waits = metrics.Of("arxtic.job.queue.oldest_wait");
        waits.Should().HaveCount(Enum.GetValues<JobKind>().Length, "one per kind");
        waits.Single(m => m.Tags["arxtic.job.kind"] == "runsection").Value.Should().Be(90);
        waits.Single(m => m.Tags["arxtic.job.kind"] == "checksource").Value.Should().Be(0);
        sizes.Concat(waits).SelectMany(m => m.Tags.Keys).Distinct().Should().BeSubsetOf(["arxtic.job.kind", "arxtic.job.state"]);
    }

    [Fact]
    public void NothingIsReported_BeforeACount_AfterAClear_OrOnceTheCountIsOld()
    {
        using var meter = new Meter(ArxticTelemetry.Name);
        using var metrics = new MetricsRecorder();
        var clock = new Clock();
        var gauges = new JobQueueGauges(meter, clock);

        metrics.Collect();
        metrics.Of("arxtic.job.queue.size").Should().BeEmpty("nothing was counted yet");

        gauges.Update([], Now);
        gauges.Clear();
        metrics.Collect();
        metrics.Of("arxtic.job.queue.size").Should().BeEmpty("the last count failed");

        gauges.Update([], Now);
        clock.Advance(JobQueueGauges.MaxAge);
        metrics.Collect();
        metrics.Of("arxtic.job.queue.size").Should().HaveCount(Enum.GetValues<JobKind>().Length * 3, "a count two minutes old is still reported");

        clock.Advance(TimeSpan.FromSeconds(1));
        var before = metrics.Of("arxtic.job.queue.size").Count;
        metrics.Collect();
        metrics.Of("arxtic.job.queue.size").Should().HaveCount(before, "an older one isn't: the worker stopped counting");
        metrics.Of("arxtic.job.queue.oldest_wait").Should().HaveCount(Enum.GetValues<JobKind>().Length, "only the earlier collection's");
    }

    [Fact]
    public async Task TheService_CountsDueScheduledAndRunningJobs_AndLeavesFinishedOnesOut()
    {
        using var meter = new Meter(ArxticTelemetry.Name);
        using var metrics = new MetricsRecorder();
        var gauges = new JobQueueGauges(meter, new Clock());
        var jobs = new InMemoryJobRepository();
        var now = DateTime.UtcNow;
        jobs.Jobs.Add(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, now.AddMinutes(-5)));
        jobs.Jobs.Add(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, now.AddMinutes(-1)));
        jobs.Jobs.Add(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, now.AddMinutes(10)));
        var running = new UpdateJob(JobKind.RunSection, Guid.NewGuid(), TriggerType.Manual, now.AddMinutes(-1));
        running.Claim("worker-1");
        jobs.Jobs.Add(running);
        var done = new UpdateJob(JobKind.RunSection, Guid.NewGuid(), TriggerType.Manual, now.AddMinutes(-1));
        done.Claim("worker-1");
        done.MarkDone();
        jobs.Jobs.Add(done);
        await using var services = new ServiceCollection().AddSingleton<IUpdateJobRepository>(jobs).BuildServiceProvider();
        var service = new JobQueueGaugeService(services.GetRequiredService<IServiceScopeFactory>(), gauges, TimeProvider.System,
            NullLogger<JobQueueGaugeService>.Instance);

        await service.CountAsync(CancellationToken.None);
        metrics.Collect();

        var sizes = metrics.Of("arxtic.job.queue.size");
        Size(sizes, "checksource", "due").Should().Be(2);
        Size(sizes, "checksource", "scheduled").Should().Be(1);
        Size(sizes, "runsection", "running").Should().Be(1, "the finished one isn't counted");
        Size(sizes, "runsection", "due").Should().Be(0);
        metrics.Of("arxtic.job.queue.oldest_wait").Single(m => m.Tags["arxtic.job.kind"] == "checksource").Value
            .Should().BeInRange(299, 330, "the older due check has waited five minutes");
    }

    [Fact]
    public async Task AFailedCount_ClearsTheGauges_AndIsLogged()
    {
        using var meter = new Meter(ArxticTelemetry.Name);
        using var metrics = new MetricsRecorder();
        var gauges = new JobQueueGauges(meter, new Clock());
        gauges.Update([], Now);
        await using var services = new ServiceCollection().BuildServiceProvider(); // no repository: the count throws
        var logger = new Logger();
        var service = new JobQueueGaugeService(services.GetRequiredService<IServiceScopeFactory>(), gauges, TimeProvider.System, logger);

        await service.CountAsync(CancellationToken.None);
        metrics.Collect();

        metrics.Of("arxtic.job.queue.size").Should().BeEmpty();
        logger.Messages.Should().ContainSingle(m => m.Contains("count the job queue"));
    }

    private static double Size(IReadOnlyList<MetricsRecorder.Measurement> sizes, string kind, string state) =>
        sizes.Single(m => m.Tags["arxtic.job.kind"] == kind && m.Tags["arxtic.job.state"] == state).Value;

    private sealed class Logger : ILogger<JobQueueGaugeService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
