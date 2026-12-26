using System.Text;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Retrieval;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// Answers <see cref="ISourceRetriever"/> (C43.4, C43.6): the snapshot must be embedded with the current model and
/// size (otherwise it's queued to be, and the caller falls back); the query is embedded
/// (<see cref="QueryEmbedder"/>); the store ranks the chunks; the best <c>Retrieval:TopK</c> that fit are kept, adjacent
/// ones joined, in source order. Every failure is logged and answers null, with no retry inside the run.
/// </summary>
public sealed class SourceRetriever(
    IOptions<RetrievalOptions> options,
    IOptions<AiOptions> aiOptions,
    IEmbeddingClient embeddings,
    ISourceChunkStore store,
    QueryEmbedder queries,
    ISnapshotEmbeddingQueue queue,
    ILogger<SourceRetriever> logger,
    TimeProvider? time = null) : ISourceRetriever
{
    /// <summary>What goes between two passages, as SourceDigest joins them.</summary>
    public const string Separator = "\n[...]\n";

    private readonly RetrievalOptions _options = options.Value;

    public bool Enabled => _options.IsActive(aiOptions.Value);

    public async Task<IReadOnlyList<RetrievedPassage>?> RetrieveAsync(Guid snapshotId, string query, int maxChars, Guid? userId, CancellationToken ct)
    {
        if (!Enabled || RetrievalQuery.Cut(query) is not { } text || maxChars <= 0)
            return null;
        try
        {
            var embedding = await store.GetEmbeddingAsync(snapshotId, ct);
            if (embedding is null || !embedding.Holds(embeddings.Model, embeddings.Dimensions, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime))
            {
                logger.LogInformation("Snapshot {SnapshotId} isn't embedded with {Model} ({Dims}) yet; queuing it", snapshotId, embeddings.Model,
                    embeddings.Dimensions);
                await queue.QueueAsync(snapshotId, ct);
                return null;
            }
            if (embedding.Status != SnapshotEmbeddingStatus.Embedded)
                return null;

            if (await queries.EmbedAsync(embedding.WorkspaceId, userId, text, ct) is not { } vector)
                return null;
            var ranked = await store.NearestAsync(snapshotId, vector, _options.TopK, ct);
            var passages = Fit(ranked, maxChars);
            return passages.Count == 0 ? null : passages;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Retrieval for snapshot {SnapshotId} failed; using excerpts instead", snapshotId);
            return null;
        }
    }

    /// <summary>
    /// The best chunks, in rank order, that fit <paramref name="maxChars"/> with a separator between passages; then in
    /// source order, adjacent chunks joined into one passage (the chunks tile the text, so the join is verbatim).
    /// </summary>
    internal static IReadOnlyList<RetrievedPassage> Fit(IReadOnlyList<ScoredChunk> ranked, int maxChars)
    {
        var picked = new List<ScoredChunk>();
        var used = 0;
        foreach (var chunk in ranked)
        {
            var length = chunk.Text.Trim().Length;
            if (length == 0)
                continue;
            var cost = length + (picked.Count > 0 ? Separator.Length : 0);
            if (used + cost > maxChars)
                continue;
            picked.Add(chunk);
            used += cost;
        }

        var passages = new List<RetrievedPassage>();
        ScoredChunk? first = null;
        var text = new StringBuilder();
        int end = 0, lastIndex = -2;
        double best = 0;
        foreach (var chunk in picked.OrderBy(c => c.ChunkIndex))
        {
            if (first is not null && chunk.ChunkIndex != lastIndex + 1)
            {
                passages.Add(Passage(first, end, text, best));
                first = null;
            }
            if (first is null)
            {
                first = chunk;
                text.Clear();
                best = chunk.Score;
            }
            text.Append(chunk.Text);
            end = chunk.Start + chunk.Length;
            best = Math.Max(best, chunk.Score);
            lastIndex = chunk.ChunkIndex;
        }
        if (first is not null)
            passages.Add(Passage(first, end, text, best));
        return passages;
    }

    private static RetrievedPassage Passage(ScoredChunk first, int end, StringBuilder text, double score)
    {
        var raw = text.ToString();
        var leading = raw.Length - raw.TrimStart().Length;
        var trimmed = raw.Trim();
        return new RetrievedPassage(first.ChunkIndex, first.Start + leading, trimmed.Length, trimmed, score);
    }
}

/// <summary>
/// Queues <see cref="JobKind.EmbedSnapshot"/> jobs in a scope of its own, so a section run's pending changes aren't
/// saved with the job. The job's unique index merges a request into a queued or running one.
/// </summary>
public sealed class SnapshotEmbeddingQueue(
    IOptions<RetrievalOptions> options,
    IOptions<AiOptions> aiOptions,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<SnapshotEmbeddingQueue> logger) : ISnapshotEmbeddingQueue
{
    public async Task QueueAsync(Guid snapshotId, CancellationToken ct)
    {
        if (!options.Value.IsActive(aiOptions.Value))
            return;
        await using var scope = scopes.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
        var job = await jobs.EnqueueAsync(new UpdateJob(JobKind.EmbedSnapshot, snapshotId, TriggerType.Schedule, time.GetUtcNow().UtcDateTime), ct);
        logger.LogDebug("Embedding of snapshot {SnapshotId} is job {JobId}", snapshotId, job.Id);
    }

    public async Task QueueIfLongAsync(Guid snapshotId, CancellationToken ct)
    {
        if (!options.Value.IsActive(aiOptions.Value))
            return;
        await using var scope = scopes.CreateAsyncScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<ISourceSnapshotRepository>().GetByIdAsync(snapshotId, ct);
        if (snapshot?.Text is not { } text || (text.Length + SourceChunker.CharsPerToken - 1) / SourceChunker.CharsPerToken < options.Value.MinSourceTokens)
            return;
        await QueueAsync(snapshotId, ct);
    }
}
