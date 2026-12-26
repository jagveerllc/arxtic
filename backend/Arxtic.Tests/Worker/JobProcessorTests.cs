using Arxtic.Application.Entitlements;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Worker;

/// <summary>
/// The job processor hands each claimed job to the handler that accepts it, fails jobs no handler accepts, and retries
/// transient failures.
/// </summary>
public class JobProcessorTests
{
    [Theory]
    [InlineData("done", "done")]
    [InlineData("no handler", "no_handler")]
    [InlineData("refused", "refused")]
    [InlineData("retry", "retried")]
    [InlineData("out of retries", "failed")]
    [InlineData("postponed", "postponed")]
    public async Task EveryAttempt_IsCounted_ByKindAndOutcome(string outcome, string recorded)
    {
        using var metrics = new MetricsRecorder();
        var job = QueuedJob();
        if (outcome == "out of retries")
            ReachLastAttempt(job);
        IReadOnlyList<IJobHandler> handlers = outcome == "no handler"
            ? []
            : [new FakeHandler(outcome switch
            {
                "refused" => () => throw new FeatureNotIncludedException(EntitlementKeys.Features.Ai),
                "retry" or "out of retries" => () => throw new InvalidOperationException("Rate limit exceeded"),
                "postponed" => () => throw new JobPostponedException(TimeSpan.FromSeconds(30), "busy"),
                _ => () => Task.CompletedTask
            })];

        await ProcessOnceAsync(job, handlers);

        var counted = metrics.Of("arxtic.jobs").Should().ContainSingle().Subject;
        counted.Value.Should().Be(1);
        counted.Tags.Should().Contain("arxtic.job.kind", "runsection").And.Contain("arxtic.job.outcome", recorded);
        metrics.Of("arxtic.job.duration").Should().ContainSingle().Which.Tags.Should().Contain("arxtic.job.outcome", recorded);
    }

    [Fact]
    public async Task ARunningJob_WritesHeartbeats_UntilItsHandlerReturns()
    {
        var job = QueuedJob();
        var jobs = new OneJob(job);
        var handler = new FakeHandler(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (jobs.Beats < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
        });
        await using var services = Services(jobs, [handler]);

        await new FastBeatingProcessor(services).ProcessCycleAsync(CancellationToken.None);
        var beats = jobs.Beats;
        await Task.Delay(200);

        beats.Should().BeGreaterThanOrEqualTo(2);
        jobs.Beats.Should().Be(beats, "the heartbeat stops with the run");
        job.Status.Should().Be(UpdateJobStatus.Done);
    }

    [Fact]
    public void TheHeartbeat_IsAQuarterOfTheStuckTimeout() =>
        JobProcessorService.HeartbeatInterval(TimeSpan.FromMinutes(15)).Should().Be(TimeSpan.FromMinutes(3.75));

    [Fact]
    public async Task AJobThatWillRetry_KeepsWhatWentWrong()
    {
        var job = QueuedJob();

        await ProcessOnceAsync(job, [new FakeHandler(() => throw new InvalidOperationException("transient"))]);

        (job.Status, job.AttemptCount, job.ErrorMessage).Should().Be((UpdateJobStatus.Queued, 1, "transient"));
    }

    [Fact]
    public async Task HostShutdown_ImmediatelyRequeuesWithoutConsumingTheLastAttempt()
    {
        var job = QueuedJob();
        ReachLastAttempt(job);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var stopping = new CancellationTokenSource();
            var interrupted = new FakeHandler(() =>
            {
                stopping.Cancel();
                return Task.FromCanceled(stopping.Token);
            });
            await using var services = Services(new OneJob(job), [interrupted]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Processor(services).ProcessCycleAsync(stopping.Token));
            job.Status.Should().Be(UpdateJobStatus.Queued);
            job.ScheduledFor.Should().BeOnOrBefore(DateTime.UtcNow);
            job.AttemptCount.Should().Be(job.MaxAttempts - 1);
        }

        await ProcessOnceAsync(job, [new FakeHandler(() => Task.CompletedTask)]);
        job.Status.Should().Be(UpdateJobStatus.Done);
        job.AttemptCount.Should().Be(job.MaxAttempts);
    }

    [Fact]
    public async Task AJob_RunsWithTheFirstHandlerThatAcceptsIt()
    {
        var job = QueuedJob();
        var declining = new FakeHandler(() => throw new InvalidOperationException("not mine"), accepts: false);
        var accepting = new FakeHandler(() => Task.CompletedTask);

        await ProcessOnceAsync(job, [declining, accepting]);

        declining.Runs.Should().Be(0);
        accepting.Runs.Should().Be(1);
        job.Status.Should().Be(UpdateJobStatus.Done);
    }

    [Fact]
    public async Task AJobNoHandlerAccepts_FailsWithoutRetries()
    {
        var job = QueuedJob();

        await ProcessOnceAsync(job, [new FakeHandler(() => Task.CompletedTask, accepts: false)]);

        job.Status.Should().Be(UpdateJobStatus.Failed);
        job.AttemptCount.Should().Be(1);
        job.ErrorMessage.Should().Contain("no handler");
    }

    [Fact]
    public async Task TheWorker_StartsAndStops_WithNoJobKinds()
    {
        var services = Services(new OneJob(null), []);
        var processor = Processor(services);

        await processor.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await processor.StopAsync(CancellationToken.None);

        // Stopped cleanly: not faulted. (Under load the loop may not have started before the stop, which cancels it.)
        processor.ExecuteTask!.IsCompleted.Should().BeTrue();
        processor.ExecuteTask.IsFaulted.Should().BeFalse();
    }

    private static UpdateJob QueuedJob() =>
        new(JobKind.RunSection, Guid.NewGuid(), TriggerType.Manual, DateTime.UtcNow.AddSeconds(-1), Guid.NewGuid());

    private static void ReachLastAttempt(UpdateJob job)
    {
        for (var i = 1; i < job.MaxAttempts; i++)
        {
            job.Claim("worker");
            job.ScheduleRetry("transient").Should().BeTrue();
        }
    }

    private static async Task ProcessOnceAsync(UpdateJob job, IReadOnlyList<IJobHandler> handlers)
    {
        await using var services = Services(new OneJob(job), handlers);
        await Processor(services).ProcessCycleAsync(CancellationToken.None);
    }

    private static ServiceProvider Services(OneJob jobs, IReadOnlyList<IJobHandler> handlers)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddScoped<IUpdateJobRepository>(_ => jobs);
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        return services.BuildServiceProvider();
    }

    private static JobProcessorService Processor(ServiceProvider services) => new(
        services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new WorkerOptions { PollIntervalMs = 10 }),
        services.GetRequiredService<ILogger<JobProcessorService>>());

    private sealed class FakeHandler(Func<Task> run, bool accepts = true) : IJobHandler
    {
        public int Runs { get; private set; }
        public bool CanRun(UpdateJob job) => accepts;
        public Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
        {
            Runs++;
            return run();
        }
        public Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
    }

    /// <summary>A processor whose stuck timeout is 200 ms, so it beats every 50 ms.</summary>
    private sealed class FastBeatingProcessor(ServiceProvider services) : JobProcessorService(
        services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new WorkerOptions { PollIntervalMs = 10 }),
        services.GetRequiredService<ILogger<JobProcessorService>>(),
        JobLane.Pipeline, workers: 1, stuckTimeout: TimeSpan.FromMilliseconds(200), maxDuration: null);

    /// <summary>Hands out one job (or none), once.</summary>
    private sealed class OneJob(UpdateJob? job) : IUpdateJobRepository
    {
        private bool _claimed;
        private int _beats;

        public int Beats => Volatile.Read(ref _beats);

        public Task<bool> BeatAsync(Guid jobId, string lockId, int attempt, DateTime nowUtc, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _beats);
            return Task.FromResult(job is { Status: UpdateJobStatus.Running } running && running.LockedBy == lockId);
        }

        public Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default)
        {
            if (job is null || _claimed || job.Status != UpdateJobStatus.Queued)
                return Task.FromResult<UpdateJob?>(null);
            _claimed = true;
            job.Claim(lockId);
            return Task.FromResult<UpdateJob?>(job);
        }
        public Task<UpdateJob> EnqueueAsync(UpdateJob newJob, CancellationToken cancellationToken = default, bool merge = true) => Task.FromResult(newJob);
        public Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(job);
        public Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) => Task.FromResult<UpdateJob?>(null);
        public Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) => Task.FromResult(job);
        public Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UpdateJob>>([]);
        public Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
