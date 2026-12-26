using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Retrieval;

/// <summary>
/// A piece of a source snapshot's text with its embedding (CONTRACTS C43.2). A snapshot's chunks tile its text in
/// order: <see cref="StartOffset"/> and <see cref="Length"/> place <see cref="Text"/> in it, so a passage made of
/// chunks is verbatim source text. Chunks reference their source, snapshot and workspace by id only (those live in other
/// contexts) and go when their snapshot does.
/// </summary>
public class SourceChunk
{
    public Guid Id { get; private set; }
    public Guid SourceId { get; private set; }
    public Guid SnapshotId { get; private set; }
    public Guid WorkspaceId { get; private set; }

    /// <summary>The chunk's place in the snapshot, from 0.</summary>
    public int ChunkIndex { get; private set; }

    /// <summary>Where <see cref="Text"/> starts in the snapshot's text, in characters.</summary>
    public int StartOffset { get; private set; }

    public int Length { get; private set; }

    /// <summary>The snapshot's text from <see cref="StartOffset"/>, exactly (line breaks included).</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>Tokens, estimated at four characters each.</summary>
    public int TokenEstimate { get; private set; }

    /// <summary>The embedding model that made <see cref="Embedding"/>.</summary>
    public string Model { get; private set; } = string.Empty;

    /// <summary>How many values <see cref="Embedding"/> has.</summary>
    public int Dims { get; private set; }

    /// <summary>What the text means, as a <see cref="PackedVector"/>.</summary>
    public byte[] Embedding { get; private set; } = [];

    public DateTime CreatedAt { get; private set; }

    private SourceChunk() { } // For EF Core

    public SourceChunk(
        Guid sourceId, Guid snapshotId, Guid workspaceId, int chunkIndex, int startOffset, string text, int tokenEstimate,
        string model, byte[] embedding, DateTime createdAt)
    {
        if (snapshotId == Guid.Empty)
            throw new ArgumentException("Snapshot id is required", nameof(snapshotId));
        if (chunkIndex < 0 || startOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(chunkIndex), "Chunk index and offset must not be negative");
        if (string.IsNullOrEmpty(model))
            throw new RuleException(400, "Model is required");
        if (embedding.Length == 0)
            throw new RuleException(400, "Embedding is required");

        Id = Guid.NewGuid();
        SourceId = sourceId;
        SnapshotId = snapshotId;
        WorkspaceId = workspaceId;
        ChunkIndex = chunkIndex;
        StartOffset = startOffset;
        Length = text.Length;
        Text = text;
        TokenEstimate = tokenEstimate;
        Model = model;
        Dims = embedding.Length;
        Embedding = embedding;
        CreatedAt = createdAt;
    }
}

/// <summary>What embedding a snapshot came to.</summary>
public enum SnapshotEmbeddingStatus
{
    /// <summary>Every chunk has its embedding: retrieval can answer for the snapshot.</summary>
    Embedded,

    /// <summary>The text makes more chunks than <c>Retrieval:MaxChunksPerSnapshot</c>; none are embedded, and runs use excerpts.</summary>
    Partial,

    /// <summary>The text is under <c>Retrieval:MinSourceTokens</c>; nothing is embedded.</summary>
    TooSmall,

    /// <summary>
    /// The provider refused it, or answered unusably (a model that refuses the size, a reply of another size); nothing
    /// is embedded, and it isn't tried again before <see cref="SnapshotEmbedding.RetryAt"/>.
    /// </summary>
    Failed
}

/// <summary>
/// One snapshot's embedding (the Retrieval context's <c>snapshot_embeddings</c>): its status, and the model and size it
/// was made with, so a change of either sends the snapshot back to be embedded again. A snapshot without a row hasn't
/// been embedded yet.
/// </summary>
public class SnapshotEmbedding
{
    public Guid SnapshotId { get; private set; }
    public Guid SourceId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public SnapshotEmbeddingStatus Status { get; private set; }
    public string Model { get; private set; } = string.Empty;
    public int Dims { get; private set; }

    /// <summary>The chunks stored (none unless <see cref="SnapshotEmbeddingStatus.Embedded"/>).</summary>
    public int Chunks { get; private set; }

    /// <summary>The tokens embedding took, as the provider counted them (or estimated).</summary>
    public long Tokens { get; private set; }

    public DateTime CreatedAt { get; private set; }

    /// <summary>How many times in a row embedding it failed with this model and size (<see cref="SnapshotEmbeddingStatus.Failed"/>).</summary>
    public int Failures { get; private set; }

    /// <summary>When a failed one may be tried again; null unless <see cref="SnapshotEmbeddingStatus.Failed"/>.</summary>
    public DateTime? RetryAt { get; private set; }

    private SnapshotEmbedding() { } // For EF Core

    public SnapshotEmbedding(
        Guid snapshotId, Guid sourceId, Guid workspaceId, SnapshotEmbeddingStatus status, string model, int dims, int chunks, long tokens,
        DateTime createdAt)
    {
        if (snapshotId == Guid.Empty)
            throw new ArgumentException("Snapshot id is required", nameof(snapshotId));

        SnapshotId = snapshotId;
        SourceId = sourceId;
        WorkspaceId = workspaceId;
        Status = status;
        Model = model;
        Dims = dims;
        Chunks = chunks;
        Tokens = tokens;
        CreatedAt = createdAt;
    }

    /// <summary>A failed embedding, the <paramref name="failures"/>th in a row, to be tried again at <paramref name="retryAt"/>.</summary>
    public static SnapshotEmbedding Failed(
        Guid snapshotId, Guid sourceId, Guid workspaceId, string model, int dims, long tokens, int failures, DateTime retryAt, DateTime now) =>
        new(snapshotId, sourceId, workspaceId, SnapshotEmbeddingStatus.Failed, model, dims, 0, tokens, now)
        {
            Failures = Math.Max(1, failures),
            RetryAt = retryAt
        };

    /// <summary>Whether it was made with this model and size, so it still holds.</summary>
    public bool Matches(string model, int dims) => Model == model && Dims == dims;

    /// <summary>
    /// Whether it still holds for this model and size at <paramref name="now"/>: made with them, and not a failure that
    /// is due to be tried again.
    /// </summary>
    public bool Holds(string model, int dims, DateTime now) =>
        Matches(model, dims) && !(Status == SnapshotEmbeddingStatus.Failed && RetryAt is { } retry && retry <= now);
}
