using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Sources.Hooks;

/// <summary>
/// <see cref="ISourceHookStore"/> in PostgreSQL: <c>source_hooks</c> and <c>hook_deliveries</c> of the Sources context
/// (CONTRACTS C34.1). What anonymous requests write goes straight to the database, so a burst of hooks writes only what
/// changed: a delivery is one insert that a replay conflicts with, and the received and accepted times are updated at
/// most once a minute.
/// </summary>
public sealed class SourceHookStore(SourcesDbContext db) : ISourceHookStore
{
    public Task<SourceHook?> GetBySourceAsync(Guid sourceId, CancellationToken cancellationToken) =>
        db.SourceHooks.FirstOrDefaultAsync(h => h.SourceId == sourceId, cancellationToken);

    public Task<SourceHook?> GetByHookIdAsync(string hookId, CancellationToken cancellationToken) =>
        db.SourceHooks.AsNoTracking().FirstOrDefaultAsync(h => h.HookId == hookId, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, SourceHook>> ListBySourcesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken)
    {
        if (sourceIds.Count == 0)
            return new Dictionary<Guid, SourceHook>();
        var ids = sourceIds.Distinct().ToList();
        return await db.SourceHooks.AsNoTracking().Where(h => ids.Contains(h.SourceId)).ToDictionaryAsync(h => h.SourceId, cancellationToken);
    }

    public async Task AddAsync(SourceHook hook, CancellationToken cancellationToken) =>
        await db.SourceHooks.AddAsync(hook, cancellationToken);

    public async Task DeleteAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await db.SourceHooks.Where(h => h.SourceId == sourceId).ExecuteDeleteAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);

    public async Task TouchAsync(Guid sourceId, DateTime atUtc, bool accepted, CancellationToken cancellationToken)
    {
        var at = Utc(atUtc);
        var before = at - SourceHook.ActivityResolution;
        await db.SourceHooks
            .Where(h => h.SourceId == sourceId
                        && (h.LastReceivedAt == null || h.LastReceivedAt < before
                            || (accepted && (h.LastAcceptedAt == null || h.LastAcceptedAt < before))))
            .ExecuteUpdateAsync(set => set
                .SetProperty(h => h.LastReceivedAt, h => h.LastReceivedAt == null || h.LastReceivedAt < before ? at : h.LastReceivedAt)
                .SetProperty(h => h.LastAcceptedAt,
                    h => accepted && (h.LastAcceptedAt == null || h.LastAcceptedAt < before) ? at : h.LastAcceptedAt),
                cancellationToken);
    }

    public async Task<bool> TryRecordDeliveryAsync(string provider, string deliveryKey, DateTime receivedAtUtc, CancellationToken cancellationToken)
    {
        var at = Utc(receivedAtUtc);
        // ON CONFLICT rather than an insert that fails: a replay is the expected case, and leaves the context clean.
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO hook_deliveries (provider, delivery_key, received_at) VALUES ({provider}, {deliveryKey}, {at})
            ON CONFLICT (provider, delivery_key) DO NOTHING
            """, cancellationToken) == 1;
    }

    public Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken cancellationToken) =>
        db.HookDeliveries.Where(d => d.Provider == provider && d.DeliveryKey == deliveryKey).ExecuteDeleteAsync(cancellationToken);

    public async Task<int> PruneDeliveriesAsync(DateTime receivedBeforeUtc, CancellationToken cancellationToken)
    {
        var before = Utc(receivedBeforeUtc);
        return await db.HookDeliveries.Where(d => d.ReceivedAt < before).ExecuteDeleteAsync(cancellationToken);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
