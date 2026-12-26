using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// The job processor keeps claiming while jobs are waiting (it only sleeps <c>Worker:PollIntervalMs</c> when none is),
/// and runs <c>Worker:MaxConcurrentJobs</c> at once.
/// </summary>
public sealed class WorkerThroughputTests
{
    [Fact]
    public async Task WaitingJobs_RunOneAfterAnother_WithoutAPollInterval()
    {
        var jobs = new InMemoryJobRepository();
        for (var i = 0; i < 5; i++)
            await jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow.AddSeconds(-1)));
        var handler = new CountingHandler();

        await RunUntilAsync(jobs, handler, new WorkerOptions { PollIntervalMs = 60_000 }, () => jobs.Jobs.All(j => j.Status == UpdateJobStatus.Done));

        handler.Runs.Should().Be(5, "a 60 s poll interval only applies when nothing is waiting");
    }

    [Fact]
    public async Task MaxConcurrentJobs_RunsThatManyAtOnce()
    {
        var jobs = new InMemoryJobRepository();
        for (var i = 0; i < 2; i++)
            await jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow.AddSeconds(-1)));
        var handler = new CountingHandler { Barrier = 2 };

        await RunUntilAsync(jobs, handler, new WorkerOptions { PollIntervalMs = 50, MaxConcurrentJobs = 2 },
            () => jobs.Jobs.All(j => j.Status == UpdateJobStatus.Done));

        handler.MostAtOnce.Should().Be(2);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(16, true)]
    [InlineData(17, false)]
    public void MaxConcurrentJobs_IsValidated(int value, bool valid)
    {
        var validator = new WorkerOptionsValidator();

        validator.Validate(null, new WorkerOptions { MaxConcurrentJobs = value }).Succeeded.Should().Be(valid);
    }

    private static async Task RunUntilAsync(InMemoryJobRepository jobs, IJobHandler handler, WorkerOptions options, Func<bool> done)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IUpdateJobRepository>(jobs)
            .AddSingleton(handler)
            .BuildServiceProvider();
        var processor = new JobProcessorService(
            services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), services.GetRequiredService<ILogger<JobProcessorService>>());

        await processor.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await processor.StopAsync(CancellationToken.None);
        done().Should().BeTrue("every job ran within the deadline");
    }

    private sealed class CountingHandler : IJobHandler
    {
        private int _running;
        private int _arrived;
        private readonly TaskCompletionSource _together = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Runs { get; private set; }
        public int MostAtOnce { get; private set; }

        /// <summary>When set, each run waits until this many runs have started.</summary>
        public int Barrier { get; init; }

        public bool CanRun(UpdateJob job) => true;

        public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _running);
            lock (this)
            {
                Runs++;
                MostAtOnce = Math.Max(MostAtOnce, now);
            }
            if (Barrier > 0)
            {
                if (Interlocked.Increment(ref _arrived) >= Barrier)
                    _together.TrySetResult();
                await _together.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            Interlocked.Decrement(ref _running);
        }

        public Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
    }
}
