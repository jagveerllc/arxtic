using System.Text;
using System.Text.RegularExpressions;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Retrieval;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Retrieval;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Fakes;

/// <summary>
/// The e2e stub model's embeddings (CONTRACTS C43.7) in process: each lowercase word (letters and digits) hashed with
/// FNV-1a into a dimension and counted, then normalized; no words gives the first axis. Usage is the word count. It can
/// fail, hang or answer with the wrong size, for the fallbacks.
/// </summary>
public sealed partial class StubEmbeddingClient(string model = StubEmbeddingClient.ModelName, int dimensions = 768) : IEmbeddingClient
{
    public const string ModelName = "e2e-arxtic-embed";

    public string Model { get; set; } = model;
    public int Dimensions { get; set; } = dimensions;

    /// <summary>Every call fails as a provider answering 500 does.</summary>
    public bool Fail { get; set; }

    /// <summary>Every call is refused as a provider answering 400 does (a model that won't take the size).</summary>
    public bool Refuse { get; set; }

    /// <summary>Every call waits this long first (honouring cancellation).</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Vectors come back this size instead of <see cref="Dimensions"/>.</summary>
    public int? ReplyDimensions { get; set; }

    /// <summary>What was embedded, and the title it was given; a query has none.</summary>
    public List<(IReadOnlyList<string> Inputs, string? Title)> Calls { get; } = [];

    /// <summary>The queries among <see cref="Calls"/>.</summary>
    public List<string> Queries { get; } = [];

    public Task<EmbeddingResult> EmbedQueryAsync(string query, CancellationToken ct)
    {
        lock (Calls)
            Queries.Add(query);
        return EmbedAsync([query], null, ct);
    }

    public async Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> inputs, string? title, CancellationToken ct)
    {
        lock (Calls)
            Calls.Add((inputs.ToList(), title));
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, ct);
        if (Fail)
            throw new HttpRequestException("AI provider 'openai' returned 500 Internal Server Error.", null, System.Net.HttpStatusCode.InternalServerError);
        if (Refuse)
            throw new HttpRequestException("AI provider 'openai' returned 400 Bad Request: This model does not support dimensions.", null,
                System.Net.HttpStatusCode.BadRequest);
        var words = inputs.Sum(i => Words(i).Count);
        var size = ReplyDimensions ?? Dimensions;
        var vectors = inputs.Select(i => Embed(i, size)).ToList();
        if (size != Dimensions)
            throw new EmbeddingException($"The stub returned {size} dimensions, not {Dimensions}.", words);
        return new EmbeddingResult(vectors, words);
    }

    public static IReadOnlyList<string> Words(string text) => WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();

    public static uint Fnv1a(string word)
    {
        var hash = 0x811c9dc5u;
        foreach (var b in Encoding.UTF8.GetBytes(word))
        {
            hash ^= b;
            hash *= 0x01000193u;
        }
        return hash;
    }

    public static byte[] Embed(string text, int dimensions)
    {
        var counts = new double[dimensions];
        var words = Words(text);
        foreach (var word in words)
            counts[Fnv1a(word) % (uint)dimensions] += 1;
        if (words.Count == 0)
            counts[0] = 1;
        var norm = Math.Sqrt(counts.Sum(c => c * c));
        return PackedVector.Pack(counts.Select(c => (float)(c / norm)).ToArray());
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}

/// <summary>The Retrieval context in memory, ranking as the store does.</summary>
public sealed class InMemoryChunkStore : ISourceChunkStore
{
    public List<SnapshotEmbedding> Embeddings { get; } = [];
    public List<SourceChunk> Chunks { get; } = [];

    /// <summary>Whose snapshots <see cref="EmbedAsync"/> embeds.</summary>
    public Guid WorkspaceId { get; set; }

    /// <summary>Snapshots that still exist, for <see cref="PruneAsync"/>.</summary>
    public Func<Guid, bool> SnapshotExists { get; set; } = _ => true;

    public Task<SnapshotEmbedding?> GetEmbeddingAsync(Guid snapshotId, CancellationToken ct) =>
        Task.FromResult(Embeddings.FirstOrDefault(e => e.SnapshotId == snapshotId));

    public Task<IReadOnlyList<ScoredChunk>> NearestAsync(Guid snapshotId, byte[] query, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ScoredChunk>>(Chunks.Where(c => c.SnapshotId == snapshotId)
            .Select(c => new ScoredChunk(c.ChunkIndex, c.StartOffset, c.Length, c.Text, PackedVector.Similarity(c.Embedding, query)))
            .OrderByDescending(c => c.Score).ThenBy(c => c.ChunkIndex).Take(limit).ToList());

    public Task SaveAsync(SnapshotEmbedding embedding, IReadOnlyList<SourceChunk> chunks, CancellationToken ct)
    {
        Chunks.RemoveAll(c => c.SourceId == embedding.SourceId || c.SnapshotId == embedding.SnapshotId);
        Embeddings.RemoveAll(e => e.SourceId == embedding.SourceId || e.SnapshotId == embedding.SnapshotId);
        Embeddings.Add(embedding);
        Chunks.AddRange(chunks);
        return Task.CompletedTask;
    }

    public Task<int> PruneAsync(CancellationToken ct)
    {
        var deleted = Chunks.RemoveAll(c => !SnapshotExists(c.SnapshotId));
        Embeddings.RemoveAll(e => !SnapshotExists(e.SnapshotId));
        return Task.FromResult(deleted);
    }

    /// <summary>Chunks and embeds <paramref name="text"/> as the job would, with <paramref name="client"/>.</summary>
    public async Task EmbedAsync(Guid sourceId, Guid snapshotId, string text, IEmbeddingClient client, int chunkTokens = 400)
    {
        var chunks = SourceChunker.Split(text, chunkTokens);
        var vectors = new List<byte[]>();
        foreach (var part in chunks.Chunk(IEmbeddingClient.MaxInputs))
            vectors.AddRange((await client.EmbedAsync(part.Select(c => c.Input).ToList(), null, default)).Vectors);
        var now = DateTime.UtcNow;
        await SaveAsync(new SnapshotEmbedding(snapshotId, sourceId, WorkspaceId, SnapshotEmbeddingStatus.Embedded, client.Model, client.Dimensions,
                chunks.Count, 0, now),
            chunks.Select((c, i) => new SourceChunk(sourceId, snapshotId, WorkspaceId, c.Index, c.Start, c.Text, c.TokenEstimate, client.Model, vectors[i], now)).ToList(),
            default);
    }
}

/// <summary>Passages close to every query, set by the test. Keeping them is <c>PostgresRelatedDocumentsTests</c>'.</summary>
public sealed class FakePassageStore : IPassageStore
{
    public List<PassageMatch> Nearest { get; } = [];

    public Task<IReadOnlyList<PassageMatch>> NearestAsync(
        SearchScope scope, string model, byte[] query, double minSimilarity, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PassageMatch>>(Nearest.Where(p => p.Score >= minSimilarity && !scope.Hidden.Contains(p.DocumentId)).ToList());

    public Task<IReadOnlyList<Guid>> ListWorkspacesDueAsync(string model, int dims, DateTime now, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public Task<IReadOnlyList<DuePassages>> ListDueAsync(
        Guid workspaceId, string model, int dims, DateTime now, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> TryTakeAsync(DocumentEmbedding embedding, DateTime now, DateTime until, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public Task<IReadOnlyDictionary<string, byte[]>> ListEmbeddingsAsync(
        Guid documentId, string model, int dims, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task SaveAsync(DocumentEmbedding embedding, IReadOnlyList<DocumentPassage> passages, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public Task PutOffAsync(DocumentEmbedding embedding, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Records the snapshots queued for embedding.</summary>
public sealed class RecordingEmbeddingQueue : ISnapshotEmbeddingQueue
{
    public List<Guid> Queued { get; } = [];

    public Task QueueAsync(Guid snapshotId, CancellationToken ct)
    {
        Queued.Add(snapshotId);
        return Task.CompletedTask;
    }

    public Task QueueIfLongAsync(Guid snapshotId, CancellationToken ct) => QueueAsync(snapshotId, ct);
}

/// <summary>A workspace that pays for embeddings, its Owner and a Member, and what they were charged.</summary>
public sealed class EmbeddingBill
{
    private readonly InMemoryWorkspaceRepository _workspaces = new();

    public EmbeddingBill()
    {
        Workspace = _workspaces.AddTeam("Acme", Owner.Id);
        _workspaces.AddMember(Workspace, Member, WorkspaceRole.Member);
    }

    public User Owner { get; } = new("owner-sub", "Owner", "owner@example.com");
    public User Member { get; } = new("member-sub", "Member", "member@example.com");
    public Workspace Workspace { get; }
    public RecordingUsageMeter Usage { get; } = new();

    public EmbeddingMeter Meter(RetrievalOptions? options = null) => new(
        new AiGenerationGate(_workspaces, new InMemoryUserRepository(Owner, Member), Usage, TimeProvider.System, NullLogger<AiGenerationGate>.Instance),
        Usage, Options.Create(options ?? RetrievalTestOptions.On()), NullLogger<EmbeddingMeter>.Instance);
}

/// <summary>Options for retrieval on with the stub model, as the e2e stack sets them.</summary>
public static class RetrievalTestOptions
{
    public static AiOptions Ai() => new() { Provider = AiProvider.OpenAI, BaseUrl = "http://stub-model:8080/v1", Model = "e2e-arxtic" };

    public static RetrievalOptions On(Action<RetrievalOptions>? change = null)
    {
        var options = new RetrievalOptions { Enabled = true, Model = StubEmbeddingClient.ModelName };
        change?.Invoke(options);
        return options;
    }
}
