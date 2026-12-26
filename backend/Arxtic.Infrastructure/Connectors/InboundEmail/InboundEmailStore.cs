using System.Text.Json;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Sources;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

/// <summary>
/// <see cref="IInboundEmailStore"/> in PostgreSQL: <c>inbound_messages</c> and <c>inbound_addresses</c> of the Sources
/// context (CONTRACTS C40.4). A message is one insert that a repeated Message-ID conflicts with, so two deliveries of
/// the same message at once store it once.
/// </summary>
public sealed class InboundEmailStore(SourcesDbContext db) : IInboundEmailStore
{
    /// <summary>As the context's <c>attachments</c> converter writes them.</summary>
    private static readonly JsonSerializerOptions AttachmentsJson = new(JsonSerializerDefaults.Web);

    public Task<InboundAddress?> GetAddressAsync(Guid sourceId, CancellationToken ct) =>
        db.InboundAddresses.FirstOrDefaultAsync(a => a.SourceId == sourceId, ct);

    public async Task<IReadOnlyDictionary<Guid, InboundAddress>> ListAddressesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken ct)
    {
        if (sourceIds.Count == 0)
            return new Dictionary<Guid, InboundAddress>();
        var ids = sourceIds.Distinct().ToList();
        return await db.InboundAddresses.AsNoTracking().Where(a => ids.Contains(a.SourceId)).ToDictionaryAsync(a => a.SourceId, ct);
    }

    public async Task<IReadOnlyList<InboundAddress>> FindAddressesAsync(IReadOnlyCollection<string> tokenHashes, CancellationToken ct)
    {
        if (tokenHashes.Count == 0)
            return [];
        var hashes = tokenHashes.Distinct(StringComparer.Ordinal).ToList();
        return await db.InboundAddresses.AsNoTracking().Where(a => hashes.Contains(a.TokenHash)).ToListAsync(ct);
    }

    public async Task AddAddressAsync(InboundAddress address, CancellationToken ct) =>
        await db.InboundAddresses.AddAsync(address, ct);

    public Task<bool> HasMessageAsync(Guid sourceId, string messageIdHash, CancellationToken ct) =>
        db.InboundMessages.AnyAsync(m => m.SourceId == sourceId && m.MessageIdHash == messageIdHash, ct);

    public Task<bool> HasDeliveryAsync(string provider, string deliveryKey, CancellationToken ct) =>
        db.HookDeliveries.AnyAsync(d => d.Provider == provider && d.DeliveryKey == deliveryKey, ct);

    public Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken ct) =>
        db.HookDeliveries.Where(d => d.Provider == provider && d.DeliveryKey == deliveryKey).ExecuteDeleteAsync(ct);

    public Task<int> CountReceivedSinceAsync(Guid sourceId, DateTime sinceUtc, CancellationToken ct)
    {
        var since = Utc(sinceUtc);
        return db.InboundMessages.CountAsync(m => m.SourceId == sourceId && m.ReceivedAt >= since, ct);
    }

    public async Task<bool> TryAddMessageAsync(InboundMessage message, CancellationToken ct)
    {
        var attachments = JsonSerializer.Serialize(message.Attachments, AttachmentsJson);
        DateTime? sentAt = message.SentAt is { } sent ? Utc(sent) : null;
        // ON CONFLICT rather than an insert that fails: a repeated message is expected, and leaves the context clean.
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO inbound_messages
                (id, source_id, received_at, message_id_hash, sender_name, subject, sent_at, body_markdown, attachments, raw_bytes)
            VALUES ({message.Id}, {message.SourceId}, {Utc(message.ReceivedAt)}, {message.MessageIdHash}, {message.SenderName},
                {message.Subject}, {sentAt}, {message.BodyMarkdown}, CAST({attachments} AS jsonb), {message.RawBytes})
            ON CONFLICT (source_id, message_id_hash) DO NOTHING
            """, ct) == 1;
    }

    public async Task<IReadOnlyList<InboundMessage>> ListRecentAsync(Guid sourceId, DateTime sinceUtc, int max, CancellationToken ct)
    {
        var since = Utc(sinceUtc);
        return await db.InboundMessages.AsNoTracking()
            .Where(m => m.SourceId == sourceId && m.ReceivedAt >= since)
            .OrderByDescending(m => m.ReceivedAt).ThenByDescending(m => m.Id)
            .Take(max)
            .ToListAsync(ct);
    }

    public async Task<int> PruneAsync(DateTime beforeUtc, int keepPerSource, CancellationToken ct)
    {
        var before = Utc(beforeUtc);
        return await db.Database.ExecuteSqlAsync($"""
            WITH ranked AS (
                SELECT id, received_at,
                       row_number() OVER (PARTITION BY source_id ORDER BY received_at DESC, id) AS position
                FROM inbound_messages)
            DELETE FROM inbound_messages AS m
            USING ranked AS r
            WHERE m.id = r.id AND (r.received_at < {before} OR r.position > {keepPerSource})
            """, ct);
    }

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
