using Arxtic.Domain.Retrieval;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// Embeddings from the provider <c>Retrieval:*</c> names (CONTRACTS C43.3), through the AI layer's HTTP clients and the
/// operator's model endpoint, as <c>Ai:*</c> calls are: never through the source guard.
/// </summary>
public interface IEmbeddingClient
{
    /// <summary>The model the vectors come from (<c>Retrieval:Model</c>).</summary>
    string Model { get; }

    /// <summary>The size every vector has (<c>Retrieval:Dimensions</c>).</summary>
    int Dimensions { get; }

    /// <summary>
    /// The vectors of texts to be found, one each and in order: at most <see cref="MaxInputs"/> per call, all from what is
    /// called <paramref name="title"/>.
    /// </summary>
    /// <exception cref="EmbeddingException">The reply has the wrong count or size of vectors.</exception>
    /// <exception cref="HttpRequestException">The provider answered with an error.</exception>
    /// <exception cref="FeatureDisabledException">Retrieval is off.</exception>
    Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, string? title, CancellationToken ct);

    /// <summary>The vector of what somebody looks for, to compare with those of <see cref="EmbedAsync"/>; it fails as that does.</summary>
    Task<EmbeddingResult> EmbedQueryAsync(string query, CancellationToken ct);

    /// <summary>The most texts one call takes (C43.3).</summary>
    public const int MaxInputs = 64;
}

/// <param name="Vectors">Each a <see cref="PackedVector"/>.</param>
/// <param name="Tokens">What the provider counted, or an estimate (four characters a token) when it reports none.</param>
public sealed record EmbeddingResult(IReadOnlyList<byte[]> Vectors, long Tokens);

/// <summary>
/// The provider's reply can't be used: the wrong number of vectors, or vectors of another size. <see cref="Tokens"/> is
/// what the provider counted for it anyway, so it can still be metered.
/// </summary>
public sealed class EmbeddingException(string message, long tokens = 0) : Exception(message)
{
    public long Tokens { get; } = tokens;
}

/// <summary>
/// The passages of a snapshot most relevant to a query (CONTRACTS C43.4), ranked by the embeddings of its chunks.
/// </summary>
public interface ISourceRetriever
{
    /// <summary>Retrieval is on (<c>Retrieval:Enabled</c>, with a provider and model).</summary>
    bool Enabled { get; }

    /// <summary>
    /// Verbatim passages of the snapshot's text most relevant to <paramref name="query"/>, in source order, within
    /// <paramref name="maxChars"/> (counting a <c>[...]</c> line between passages). Null when retrieval can't answer:
    /// off, not embedded yet, partial, no usage left, the provider failing, a model or dimension mismatch. It never throws
    /// for those. <paramref name="userId"/> is charged for embedding the query, an Owner when it is null.
    /// </summary>
    Task<IReadOnlyList<RetrievedPassage>?> RetrieveAsync(Guid snapshotId, string query, int maxChars, Guid? userId, CancellationToken ct);
}

/// <summary>A run of adjacent chunks: where it starts in the snapshot's text, its length and text, and its best score.</summary>
public sealed record RetrievedPassage(int ChunkIndex, int Start, int Length, string Text, double Score);

/// <summary>A chunk ranked for a query: its place, its text, and its cosine similarity to the query.</summary>
public sealed record ScoredChunk(int ChunkIndex, int Start, int Length, string Text, double Score);

/// <summary>The Retrieval context's chunks and snapshot embeddings (C43.2).</summary>
public interface ISourceChunkStore
{
    Task<SnapshotEmbedding?> GetEmbeddingAsync(Guid snapshotId, CancellationToken ct);

    /// <summary>
    /// The <paramref name="limit"/> chunks of the snapshot closest to <paramref name="query"/> by cosine similarity, best
    /// first (ties by chunk index).
    /// </summary>
    Task<IReadOnlyList<ScoredChunk>> NearestAsync(Guid snapshotId, byte[] query, int limit, CancellationToken ct);

    /// <summary>
    /// Stores the snapshot's embedding and its chunks in one transaction, replacing what the snapshot had, and deletes the
    /// chunks and embeddings of the source's other snapshots (a newer one replaces them).
    /// </summary>
    Task SaveAsync(SnapshotEmbedding embedding, IReadOnlyList<SourceChunk> chunks, CancellationToken ct);

    /// <summary>Deletes the chunks and embeddings of snapshots that no longer exist (pruned, or their source deleted).</summary>
    /// <returns>How many chunks were deleted.</returns>
    Task<int> PruneAsync(CancellationToken ct);
}

/// <summary>Queues a snapshot's embedding (<c>JobKind.EmbedSnapshot</c>), in its own scope; nothing when retrieval is off.</summary>
public interface ISnapshotEmbeddingQueue
{
    /// <summary>Queues it, merging into a queued or running one.</summary>
    Task QueueAsync(Guid snapshotId, CancellationToken ct);

    /// <summary>Queues it when its text is at least <c>Retrieval:MinSourceTokens</c> long.</summary>
    Task QueueIfLongAsync(Guid snapshotId, CancellationToken ct);
}
