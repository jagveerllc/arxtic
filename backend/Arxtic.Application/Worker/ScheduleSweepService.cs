using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Worker;

/// <summary>
/// Every <c>Worker:SweepIntervalMs</c>, runs each registered <see cref="IScheduledSweep"/> in registration order, each
/// in a DI scope of its own: a sweep that fails with tracked changes can't leave them for the next one to save. One
/// sweep failing, or failing to be built, doesn't stop the others or the next cycle.
/// </summary>
public sealed class ScheduleSweepService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<ScheduledSweepType> sweeps,
    IOptions<WorkerOptions> options,
    TimeProvider time,
    ILogger<ScheduleSweepService> logger) : BackgroundService
{
    private readonly FailedTries _tries = new(time, logger);
    private readonly WorkerOptions _options = options.Value;
    private readonly List<ScheduledSweepType> _sweeps = [.. sweeps];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "ScheduleSweepService starting with sweep interval {SweepIntervalMs}ms",
            _options.SweepIntervalMs);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_options.SweepIntervalMs), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await SweepOnceAsync(stoppingToken);
        }

        logger.LogInformation("ScheduleSweepService stopping");
    }

    /// <summary>Runs every registered sweep once.</summary>
    public async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var sweep in _sweeps)
        {
            var step = $"run {sweep.Type.Name}";
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await ((IScheduledSweep)scope.ServiceProvider.GetRequiredService(sweep.Type)).SweepAsync(cancellationToken);
                _tries.Worked(step);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _tries.Failed(step, ex);
            }
        }
    }
}
