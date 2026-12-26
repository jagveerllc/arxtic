using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary><c>source_hooks</c> and <c>hook_deliveries</c> (CONTRACTS C34.1).</summary>
public interface ISourceHookStore
{
    /// <summary>The source's hook, tracked, so a change is stored by <see cref="SaveChangesAsync"/>.</summary>
    Task<SourceHook?> GetBySourceAsync(Guid sourceId, CancellationToken cancellationToken);

    /// <summary>The hook with this public ID, read only.</summary>
    Task<SourceHook?> GetByHookIdAsync(string hookId, CancellationToken cancellationToken);

    /// <summary>The hooks of these sources, by source, read only.</summary>
    Task<IReadOnlyDictionary<Guid, SourceHook>> ListBySourcesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken);

    Task AddAsync(SourceHook hook, CancellationToken cancellationToken);

    Task DeleteAsync(Guid sourceId, CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Notes a verified request at <paramref name="atUtc"/> (<c>last_received_at</c>, and <c>last_accepted_at</c> when
    /// it asked for a check), each at most once per <see cref="SourceHook.ActivityResolution"/>, so a burst of hooks
    /// isn't a burst of writes. Written on its own, whoever else holds the hook.
    /// </summary>
    Task TouchAsync(Guid sourceId, DateTime atUtc, bool accepted, CancellationToken cancellationToken);

    /// <summary>Records a delivery; false when it was recorded already (a replay).</summary>
    Task<bool> TryRecordDeliveryAsync(string provider, string deliveryKey, DateTime receivedAtUtc, CancellationToken cancellationToken);

    /// <summary>Removes a delivery recorded for a request that then failed on this side (500), so its retry is read.</summary>
    Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken cancellationToken);

    /// <summary>Deletes deliveries received before <paramref name="receivedBeforeUtc"/>; returns how many.</summary>
    Task<int> PruneDeliveriesAsync(DateTime receivedBeforeUtc, CancellationToken cancellationToken);
}
