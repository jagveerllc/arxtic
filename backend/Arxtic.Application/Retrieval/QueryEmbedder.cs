using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Usage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// The vectors of what people and runs look for, kept in memory for an hour by model, size and the SHA-256 of the query
/// (C43.4), so the sections that read the same sources and ask the same thing embed it once. One per process.
/// </summary>
public sealed class QueryEmbeddingCache : IDisposable
{
    public const int MaxEntries = 4096;

    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    public byte[]? Get(string model, int dims, string query) => _cache.Get<byte[]>(Key(model, dims, query));

    public void Set(string model, int dims, string query, byte[] vector) =>
        _cache.Set(Key(model, dims, query), vector, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });

    private static string Key(string model, int dims, string query) =>
        $"{model}:{dims}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query)))}";

    public void Dispose() => _cache.Dispose();
}

/// <summary>
/// Embeds what somebody looks for, on their workspace's usage (<see cref="EmbeddingMeter"/>); an answer from the cache is
/// free. Whoever asks can do without it: no usage left, a failure, or a provider that takes too long is logged and answers
/// null.
/// </summary>
public sealed class QueryEmbedder(
    IEmbeddingClient embeddings, QueryEmbeddingCache cache, EmbeddingMeter meter, ILogger<QueryEmbedder> logger)
{
    /// <summary>The longest it may take (C43.6), shorter in tests.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <param name="userId">Who looks, and so is charged; null charges an Owner.</param>
    public async Task<byte[]?> EmbedAsync(Guid workspaceId, Guid? userId, string query, CancellationToken ct)
    {
        if (cache.Get(embeddings.Model, embeddings.Dimensions, query) is { } known)
            return known;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            await using var hold = await meter.HoldAsync(
                workspaceId, userId, AiTokenEstimate.Of(query.Length), $"search:{Guid.NewGuid():N}", timeout.Token);
            if (hold is null)
                return null;
            var result = await embeddings.EmbedQueryAsync(query, timeout.Token);
            hold.Use(result.Tokens);
            var vector = result.Vectors[0];
            cache.Set(embeddings.Model, embeddings.Dimensions, query, vector);
            return vector;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (timeout.IsCancellationRequested)
                logger.LogWarning("Embedding a query with {Model} took over {Seconds} s", embeddings.Model, Timeout.TotalSeconds);
            else
                logger.LogWarning(ex, "Embedding a query with {Model} failed", embeddings.Model);
            return null;
        }
    }
}
