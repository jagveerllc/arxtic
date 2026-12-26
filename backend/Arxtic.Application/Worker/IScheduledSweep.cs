using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arxtic.Application.Worker;

/// <summary>
/// Work <see cref="ScheduleSweepService"/> runs every <c>Worker:SweepIntervalMs</c>, one after another, each in a DI
/// scope of its own: enqueueing due source checks and section rhythms, erasures, pruning and the other periodic work.
/// </summary>
public interface IScheduledSweep
{
    /// <summary>A short name for log lines.</summary>
    string Name { get; }

    /// <summary>One sweep, in its own DI scope. An exception is logged and the next sweep runs as usual.</summary>
    Task SweepAsync(CancellationToken cancellationToken);
}

/// <summary>A registered sweep's type, so <see cref="ScheduleSweepService"/> builds one sweep per scope, not all of them.</summary>
public sealed record ScheduledSweepType(Type Type);

public static class ScheduledSweepRegistration
{
    /// <summary>Registers a sweep, scoped, run each cycle in registration order.</summary>
    public static IServiceCollection AddScheduledSweep<TSweep>(this IServiceCollection services) where TSweep : class, IScheduledSweep
    {
        services.TryAddScoped<TSweep>();
        services.AddScoped<IScheduledSweep>(provider => provider.GetRequiredService<TSweep>());
        return services.AddSingleton(new ScheduledSweepType(typeof(TSweep)));
    }
}
