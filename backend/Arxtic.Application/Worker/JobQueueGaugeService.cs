using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Worker;

/// <summary>
/// Counts the job queue every <see cref="Interval"/> (one grouped query) for <see cref="JobQueueGauges"/>. Runs in
/// the worker, and only with telemetry on. Every worker replica counts the same queue, so dashboards take the
/// maximum over replicas, not the sum.
/// </summary>
public sealed class JobQueueGaugeService(
    IServiceScopeFactory scopes,
    JobQueueGauges gauges,
    TimeProvider clock,
    ILogger<JobQueueGaugeService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const string Step = "count the job queue for its gauges";

    private readonly FailedTries _tries = new(clock, logger);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            await CountAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One count. A failure is logged and clears the gauges until a count succeeds.</summary>
    public async Task CountAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
            var now = clock.GetUtcNow().UtcDateTime;
            gauges.Update(await jobs.CountQueueAsync(now, cancellationToken), now);
            _tries.Worked(Step);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            gauges.Clear();
            _tries.Failed(Step, e);
        }
    }
}
