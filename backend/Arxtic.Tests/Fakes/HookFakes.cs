using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;

namespace Arxtic.Tests.Fakes;

/// <summary><c>source_hooks</c> and <c>hook_deliveries</c> in memory, counting lookups by hook ID.</summary>
public sealed class InMemorySourceHookStore : ISourceHookStore
{
    public Dictionary<Guid, SourceHook> Hooks { get; } = [];
    public HashSet<(string Provider, string Key)> Deliveries { get; } = [];
    public Dictionary<(string Provider, string Key), DateTime> DeliveryTimes { get; } = [];
    public int HookIdLookups { get; private set; }

    public Task<SourceHook?> GetBySourceAsync(Guid sourceId, CancellationToken cancellationToken) =>
        Task.FromResult(Hooks.GetValueOrDefault(sourceId));

    public Task<SourceHook?> GetByHookIdAsync(string hookId, CancellationToken cancellationToken)
    {
        HookIdLookups++;
        return Task.FromResult(Hooks.Values.FirstOrDefault(h => h.HookId == hookId));
    }

    public Task<IReadOnlyDictionary<Guid, SourceHook>> ListBySourcesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<Guid, SourceHook>>(Hooks.Where(h => sourceIds.Contains(h.Key)).ToDictionary());

    public Task AddAsync(SourceHook hook, CancellationToken cancellationToken)
    {
        Hooks.Add(hook.SourceId, hook);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        Hooks.Remove(sourceId);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task TouchAsync(Guid sourceId, DateTime atUtc, bool accepted, CancellationToken cancellationToken)
    {
        if (Hooks.TryGetValue(sourceId, out var hook))
        {
            typeof(SourceHook).GetProperty(nameof(SourceHook.LastReceivedAt))!.SetValue(hook, atUtc);
            if (accepted)
                typeof(SourceHook).GetProperty(nameof(SourceHook.LastAcceptedAt))!.SetValue(hook, atUtc);
        }
        return Task.CompletedTask;
    }

    public Task<bool> TryRecordDeliveryAsync(string provider, string deliveryKey, DateTime receivedAtUtc, CancellationToken cancellationToken)
    {
        var added = Deliveries.Add((provider, deliveryKey));
        if (added)
            DeliveryTimes[(provider, deliveryKey)] = receivedAtUtc;
        return Task.FromResult(added);
    }

    public Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken cancellationToken)
    {
        Deliveries.Remove((provider, deliveryKey));
        DeliveryTimes.Remove((provider, deliveryKey));
        return Task.CompletedTask;
    }

    public Task<int> PruneDeliveriesAsync(DateTime receivedBeforeUtc, CancellationToken cancellationToken)
    {
        var old = DeliveryTimes.Where(d => d.Value < receivedBeforeUtc).Select(d => d.Key).ToList();
        foreach (var key in old)
        {
            Deliveries.Remove(key);
            DeliveryTimes.Remove(key);
        }
        return Task.FromResult(old.Count);
    }
}

/// <summary>Records check requests and answers each with <see cref="Outcome"/>.</summary>
public sealed class FakeSourceCheckRequests : ISourceCheckRequests
{
    public List<(Guid SourceId, TriggerType Trigger, Guid? RequestedBy)> Requests { get; } = [];
    public CheckRequestOutcome Outcome { get; set; } = CheckRequestOutcome.Queued;

    /// <summary>Thrown by the next request (as the database failing would be), then cleared.</summary>
    public Exception? FailNext { get; set; }

    public Task<CheckRequestResult> RequestAsync(Guid sourceId, TriggerType trigger, Guid? requestedByUserId, CancellationToken ct)
    {
        if (FailNext is { } failure)
        {
            FailNext = null;
            throw failure;
        }
        Requests.Add((sourceId, trigger, requestedByUserId));
        return Task.FromResult(new CheckRequestResult(Outcome, Guid.NewGuid()));
    }
}
