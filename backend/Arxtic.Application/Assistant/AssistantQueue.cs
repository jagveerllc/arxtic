using System.Collections.Concurrent;
using System.Threading.Channels;
using Arxtic.Domain.Assistant;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Assistant;

/// <summary>
/// The assistant's hosted background queue in the API process (CONTRACTS C28.2: in the API, not the worker, because
/// latency matters). <c>Assistant:MaxConcurrentRuns</c> requests run at once, each in its own scope; a few more wait,
/// and past that a new request is refused (429). One person has at most one request queued or running here.
/// <para>
/// It also cleans up: at startup and every minute after, requests still Running well past their wall time
/// (<see cref="AssistantOptions.StaleAfter"/>: they can't be running anywhere, so a stopped process left them) are
/// marked Failed; once a day, runs older than 30 days are deleted. The age rule, rather than "every Running row at
/// startup", keeps another API replica's live requests alone.
/// </para>
/// </summary>
public sealed class AssistantQueue(
    IServiceScopeFactory scopes,
    IOptions<AssistantOptions> options,
    TimeProvider time,
    ILogger<AssistantQueue> logger) : BackgroundService
{
    public const string StaleMessage = "The assistant stopped before it finished (the server restarted). Try again.";

    /// <summary>How often stale runs are looked for.</summary>
    public static TimeSpan CleanUpInterval { get; set; } = TimeSpan.FromMinutes(1);

    private readonly Channel<AssistantStart> _queue = Channel.CreateUnbounded<AssistantStart>(new UnboundedChannelOptions { SingleWriter = false });
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _users = [];
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private const string CleanUpStep = "clean up assistant requests";
    private readonly FailedTries _cleanUps = new(time, logger);
    private DateTime? _lastPruned;

    /// <summary>Requests queued or running at once in this process: four times the requests that run at once.</summary>
    public int Capacity => options.Value.MaxConcurrentRuns * 4;

    /// <summary>Whether <paramref name="userId"/> has a request queued or running in this process.</summary>
    public bool IsBusy(Guid userId)
    {
        lock (_gate)
            return _users.Contains(userId);
    }

    /// <summary>Holds a place for one request of <paramref name="userId"/>; false when they have one or the queue is full.</summary>
    public bool TryReserve(Guid userId)
    {
        lock (_gate)
        {
            if (_users.Contains(userId) || _users.Count >= Capacity)
                return false;
            _users.Add(userId);
            return true;
        }
    }

    public enum Reservation
    {
        Held,
        UserBusy,
        Full
    }

    /// <summary>How long a reservation waits for the person's last request to let go of its place (it saves first).</summary>
    public static TimeSpan ReserveWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// <see cref="TryReserve"/>, waiting a moment when the person's place is still held: a request is saved as finished
    /// just before its place is given back, so a next request right after it would otherwise be refused.
    /// </summary>
    public async Task<Reservation> ReserveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + ReserveWait;
        while (true)
        {
            if (TryReserve(userId))
                return Reservation.Held;
            if (!IsBusy(userId))
                return Reservation.Full;
            if (time.GetUtcNow() >= deadline)
                return Reservation.UserBusy;
            await Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken);
        }
    }

    /// <summary>Gives back a place <see cref="TryReserve"/> held.</summary>
    public void Unreserve(Guid userId)
    {
        lock (_gate)
            _users.Remove(userId);
    }

    /// <summary>Queues a request whose place is held.</summary>
    public void Enqueue(AssistantStart start)
    {
        if (!_queue.Writer.TryWrite(start))
            Unreserve(start.UserId);
    }

    /// <summary>Stops a request running in this process now (it ends Cancelled).</summary>
    public void Cancel(Guid runId)
    {
        if (_running.TryGetValue(runId, out var cancel))
        {
            try
            {
                cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It just finished.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(0, options.Value.MaxConcurrentRuns).Select(_ => WorkAsync(stoppingToken)).ToList();
        workers.Add(CleanUpLoopAsync(stoppingToken));
        await Task.WhenAll(workers);
    }

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var start in _queue.Reader.ReadAllAsync(stoppingToken))
                await RunAsync(start, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunAsync(AssistantStart start, CancellationToken stoppingToken)
    {
        using var cancel = new CancellationTokenSource();
        _running[start.RunId] = cancel;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AssistantRunner>().RunAsync(start, cancel.Token, stoppingToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Assistant request {RunId} failed outside its runner", start.RunId);
        }
        finally
        {
            _running.TryRemove(start.RunId, out _);
            Unreserve(start.UserId);
        }
    }

    private async Task CleanUpLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await CleanUpAsync(stoppingToken);
            try
            {
                await Task.Delay(CleanUpInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Marks stale Running requests Failed, and prunes old runs once a day.</summary>
    public async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var runs = scope.ServiceProvider.GetRequiredService<IAssistantRunRepository>();
            var now = time.GetUtcNow().UtcDateTime;
            var failed = await runs.FailStaleAsync(now - AssistantOptions.StaleAfter, StaleMessage, now, cancellationToken);
            if (failed > 0)
                logger.LogWarning("Marked {Count} assistant requests left running by a stopped process as failed", failed);
            if (_lastPruned is not { } last || now - last >= TimeSpan.FromDays(1))
            {
                _lastPruned = now;
                var pruned = await runs.PruneAsync(now - AssistantOptions.Retention, cancellationToken);
                logger.LogInformation("Pruned {Count} assistant requests", pruned);
            }
            _cleanUps.Worked(CleanUpStep);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _cleanUps.Failed(CleanUpStep, ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
