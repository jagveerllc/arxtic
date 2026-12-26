using Arxtic.Application.Worker;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Worker;

/// <summary>The schedule sweep runs every registered sweep each cycle, and one failing doesn't stop the rest.</summary>
public class ScheduleSweepTests
{
    [Fact]
    public async Task EverySweep_Runs_EvenAfterOneFails()
    {
        var log = new Log();
        await using var services = Services(log, s => s.AddScheduledSweep<Failing>().AddScheduledSweep<Working>());

        await Service(services).SweepOnceAsync(CancellationToken.None);

        log.Ran.Should().Equal(nameof(Failing), nameof(Working));
    }

    [Fact]
    public async Task ASweepThatCantBeBuilt_DoesntStopTheOthers()
    {
        var log = new Log();
        await using var services = Services(log, s => s.AddScheduledSweep<Unbuildable>().AddScheduledSweep<Working>());

        await Service(services).Invoking(s => s.SweepOnceAsync(CancellationToken.None)).Should().NotThrowAsync();

        log.Ran.Should().Equal(nameof(Working));
    }

    [Fact]
    public async Task EachSweep_RunsInAScopeOfItsOwn()
    {
        var log = new Log();
        await using var services = Services(log, s => s.AddScheduledSweep<Working>().AddScheduledSweep<Other>());

        await Service(services).SweepOnceAsync(CancellationToken.None);

        log.Built.Should().Equal([nameof(Working), nameof(Other)], "a cycle builds each sweep once");
        log.Scopes.Should().HaveCount(2);
        log.Scopes[0].Should().NotBeSameAs(log.Scopes[1]);
    }

    [Fact]
    public async Task TheService_RunsSweepsOnItsInterval_AndStops()
    {
        var log = new Log();
        await using var services = Services(log, s => s.AddScheduledSweep<Working>());
        var service = Service(services, intervalMs: 10);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (log.Runs < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await service.StopAsync(CancellationToken.None);

        log.Runs.Should().BeGreaterThanOrEqualTo(2);
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task WithNoSweeps_ACycleDoesNothing()
    {
        await using var services = Services(new Log(), s => s);

        await Service(services).Invoking(s => s.SweepOnceAsync(CancellationToken.None)).Should().NotThrowAsync();
    }

    private static ServiceProvider Services(Log log, Func<IServiceCollection, IServiceCollection> sweeps) =>
        sweeps(new ServiceCollection().AddLogging().AddSingleton(log).AddScoped<Marker>()).BuildServiceProvider();

    private static ScheduleSweepService Service(ServiceProvider services, int intervalMs = 60_000) => new(
        services.GetRequiredService<IServiceScopeFactory>(),
        services.GetServices<ScheduledSweepType>(),
        Options.Create(new WorkerOptions { SweepIntervalMs = intervalMs }),
        TimeProvider.System,
        services.GetRequiredService<ILogger<ScheduleSweepService>>());

    private sealed class Marker;

    private sealed class Log
    {
        private int _runs;
        public int Runs => Volatile.Read(ref _runs);
        public List<string> Built { get; } = [];
        public List<string> Ran { get; } = [];
        public List<Marker> Scopes { get; } = [];

        public void Run(string name, Marker scope)
        {
            Ran.Add(name);
            Scopes.Add(scope);
            Interlocked.Increment(ref _runs);
        }
    }

    private abstract class Sweep : IScheduledSweep
    {
        private readonly Log _log;
        private readonly Marker _scope;

        protected Sweep(Log log, Marker scope)
        {
            (_log, _scope) = (log, scope);
            log.Built.Add(Name);
        }

        public string Name => GetType().Name;

        public virtual Task SweepAsync(CancellationToken cancellationToken)
        {
            _log.Run(Name, _scope);
            return Task.CompletedTask;
        }
    }

    private sealed class Working(Log log, Marker scope) : Sweep(log, scope);

    private sealed class Other(Log log, Marker scope) : Sweep(log, scope);

    private sealed class Failing(Log log, Marker scope) : Sweep(log, scope)
    {
        public override async Task SweepAsync(CancellationToken cancellationToken)
        {
            await base.SweepAsync(cancellationToken);
            throw new InvalidOperationException("boom");
        }
    }

    private sealed class Unbuildable : IScheduledSweep
    {
        public Unbuildable() => throw new InvalidOperationException("no database");
        public string Name => nameof(Unbuildable);
        public Task SweepAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
