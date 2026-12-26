using System.Security.Cryptography.X509Certificates;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.Sources;

namespace Arxtic.Tests.Fakes;

/// <summary><c>inbound_messages</c> and <c>inbound_addresses</c> in memory.</summary>
public sealed class InMemoryInboundEmailStore : IInboundEmailStore
{
    public Dictionary<Guid, InboundAddress> Addresses { get; } = [];
    public List<InboundMessage> Messages { get; } = [];

    /// <summary>What <c>hook_deliveries</c> holds; the API tests share it with the hook store fake.</summary>
    public Func<string, string, bool> HasDelivery { get; set; } = (_, _) => false;

    public Task<InboundAddress?> GetAddressAsync(Guid sourceId, CancellationToken ct) =>
        Task.FromResult(Addresses.GetValueOrDefault(sourceId));

    public Task<IReadOnlyDictionary<Guid, InboundAddress>> ListAddressesAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, InboundAddress>>(Addresses.Where(a => sourceIds.Contains(a.Key)).ToDictionary());

    public Task<IReadOnlyList<InboundAddress>> FindAddressesAsync(IReadOnlyCollection<string> tokenHashes, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<InboundAddress>>(Addresses.Values.Where(a => tokenHashes.Contains(a.TokenHash)).ToList());

    public Task AddAddressAsync(InboundAddress address, CancellationToken ct)
    {
        Addresses.Add(address.SourceId, address);
        return Task.CompletedTask;
    }

    public Task<bool> HasMessageAsync(Guid sourceId, string messageIdHash, CancellationToken ct) =>
        Task.FromResult(Messages.Any(m => m.SourceId == sourceId && m.MessageIdHash == messageIdHash));

    public Task<bool> HasDeliveryAsync(string provider, string deliveryKey, CancellationToken ct) =>
        Task.FromResult(HasDelivery(provider, deliveryKey));

    /// <summary>Forgets a delivery; the API tests share the hook store fake's deliveries.</summary>
    public Action<string, string> ForgetDelivery { get; set; } = (_, _) => { };

    public Task ForgetDeliveryAsync(string provider, string deliveryKey, CancellationToken ct)
    {
        ForgetDelivery(provider, deliveryKey);
        return Task.CompletedTask;
    }

    public Task<int> CountReceivedSinceAsync(Guid sourceId, DateTime sinceUtc, CancellationToken ct) =>
        Task.FromResult(Messages.Count(m => m.SourceId == sourceId && m.ReceivedAt >= sinceUtc));

    /// <summary>The next store fails, as a database that's gone would.</summary>
    public bool FailNextAdd { get; set; }

    public Task<bool> TryAddMessageAsync(InboundMessage message, CancellationToken ct)
    {
        if (FailNextAdd)
        {
            FailNextAdd = false;
            throw new InvalidOperationException("The database is gone.");
        }
        if (Messages.Any(m => m.SourceId == message.SourceId && m.MessageIdHash == message.MessageIdHash))
            return Task.FromResult(false);
        Messages.Add(message);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<InboundMessage>> ListRecentAsync(Guid sourceId, DateTime sinceUtc, int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<InboundMessage>>(Messages
            .Where(m => m.SourceId == sourceId && m.ReceivedAt >= sinceUtc)
            .OrderByDescending(m => m.ReceivedAt)
            .Take(max)
            .ToList());

    public Task<int> PruneAsync(DateTime beforeUtc, int keepPerSource, CancellationToken ct)
    {
        var gone = Messages
            .GroupBy(m => m.SourceId)
            .SelectMany(g => g.OrderByDescending(m => m.ReceivedAt).Where((m, i) => m.ReceivedAt < beforeUtc || i >= keepPerSource))
            .ToList();
        foreach (var message in gone)
            Messages.Remove(message);
        return Task.FromResult(gone.Count);
    }

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>SNS's certificates and subscription confirmations, recorded; serves <see cref="Certificate"/> for any URL.</summary>
public sealed class FakeSnsClient : ISnsClient
{
    public List<Uri> CertificateFetches { get; } = [];
    public List<Uri> Confirmations { get; } = [];

    /// <summary>The PEM served; null answers no certificate.</summary>
    public string? CertificatePem { get; set; }

    public bool ConfirmAnswer { get; set; } = true;

    public Task<X509Certificate2?> GetCertificateAsync(Uri url, CancellationToken ct)
    {
        CertificateFetches.Add(url);
        return Task.FromResult(CertificatePem is null ? null : X509Certificate2.CreateFromPem(CertificatePem));
    }

    public Task<bool> ConfirmSubscriptionAsync(Uri subscribeUrl, CancellationToken ct)
    {
        Confirmations.Add(subscribeUrl);
        return Task.FromResult(ConfirmAnswer);
    }
}
