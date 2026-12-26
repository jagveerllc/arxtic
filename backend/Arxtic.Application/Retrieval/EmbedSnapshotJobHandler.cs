using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Retrieval;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// Runs <see cref="JobKind.EmbedSnapshot"/> jobs (CONTRACTS C43.3): chunks a snapshot's text and embeds the chunks.
/// <list type="bullet">
/// <item><b>What it embeds.</b> Only the source's latest successful snapshot, and only when it isn't embedded with the
/// current model and size already. Text under <c>Retrieval:MinSourceTokens</c> is marked too small; text that makes
/// more than <c>Retrieval:MaxChunksPerSnapshot</c> chunks is marked partial. Neither calls the provider.</item>
/// <item><b>Metering.</b> Each batch of at most 64 chunks is held on the workspace's usage (<see cref="EmbeddingMeter"/>), and
/// charged what the provider counted once its embeddings are there. A workspace that can't pay leaves the snapshot
/// unembedded: runs use excerpts.</item>
/// <item><b>Storing.</b> The chunks go in at the end, in one transaction that also deletes the chunks of the source's
/// older snapshots. A failure before that stores no chunks. One the provider decided (an unusable reply, or a refusal:
/// 4xx other than 408 and 429) marks the snapshot <see cref="SnapshotEmbeddingStatus.Failed"/>, to be tried again after
/// <see cref="RetryDelay"/> (15 minutes, doubling with each failure in a row, at most a day), so a model that refuses the
/// request isn't asked again on every run. Any other failure throws, and the job retries.</item>
/// </list>
/// </summary>
public sealed class EmbedSnapshotJobHandler(
    ISourceSnapshotRepository snapshots,
    ISourceRepository sources,
    IProjectRepository projects,
    ISourceChunkStore store,
    IEmbeddingClient embeddings,
    EmbeddingMeter meter,
    IOptions<RetrievalOptions> options,
    IOptions<AiOptions> aiOptions,
    TimeProvider time,
    ILogger<EmbedSnapshotJobHandler> logger) : IJobHandler
{
    /// <summary>The first wait after a failure the provider decided; it doubles with each one after.</summary>
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>The longest wait between tries.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromDays(1);

    private readonly RetrievalOptions _options = options.Value;

    /// <summary>How long to wait after the <paramref name="failures"/>th failure in a row.</summary>
    public static TimeSpan RetryDelay(int failures) =>
        TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, FirstRetryDelay.Ticks << Math.Clamp(failures - 1, 0, 16)));

    public bool CanRun(UpdateJob job) => job.Kind == JobKind.EmbedSnapshot;

    public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        if (!_options.IsActive(aiOptions.Value))
            return;
        var snapshot = await snapshots.GetByIdAsync(job.TargetId, cancellationToken);
        if (snapshot is not { Status: SourceSnapshotStatus.Succeeded, Text: { } text })
            return;
        if ((await snapshots.GetLatestSucceededAsync(snapshot.SourceId, cancellationToken))?.Id != snapshot.Id)
        {
            logger.LogInformation("Snapshot {SnapshotId} isn't its source's latest any more; not embedding it", snapshot.Id);
            return;
        }
        var existing = await store.GetEmbeddingAsync(snapshot.Id, cancellationToken);
        if (existing is not null && existing.Holds(embeddings.Model, embeddings.Dimensions, time.GetUtcNow().UtcDateTime))
            return;
        var failures = existing is { Status: SnapshotEmbeddingStatus.Failed } failed && failed.Matches(embeddings.Model, embeddings.Dimensions)
            ? failed.Failures
            : 0;
        var source = await sources.GetByIdAsync(snapshot.SourceId, cancellationToken);
        var workspaceId = source is null ? null : (await projects.GetByIdAsync(source.ProjectId, cancellationToken))?.WorkspaceId;
        if (workspaceId is not { } workspace)
            return;

        var tokens = (text.Length + SourceChunker.CharsPerToken - 1) / SourceChunker.CharsPerToken;
        if (tokens < _options.MinSourceTokens)
        {
            await MarkAsync(snapshot, workspace, SnapshotEmbeddingStatus.TooSmall, cancellationToken);
            return;
        }
        var chunks = SourceChunker.Split(text, _options.ChunkTokens);
        if (chunks.Count > _options.MaxChunksPerSnapshot)
        {
            logger.LogInformation(
                "Snapshot {SnapshotId} makes {Chunks} chunks, more than Retrieval:MaxChunksPerSnapshot ({Max}); runs use excerpts for it",
                snapshot.Id, chunks.Count, _options.MaxChunksPerSnapshot);
            await MarkAsync(snapshot, workspace, SnapshotEmbeddingStatus.Partial, cancellationToken);
            return;
        }

        var vectors = new List<byte[]>(chunks.Count);
        long used = 0;
        // A retry performs new provider calls. Never reuse an old hold, including a released one.
        var attempt = Guid.NewGuid();
        for (var batch = 0; batch * IEmbeddingClient.MaxInputs < chunks.Count; batch++)
        {
            var part = chunks.Skip(batch * IEmbeddingClient.MaxInputs).Take(IEmbeddingClient.MaxInputs).ToList();
            var estimate = part.Sum(c => (long)c.TokenEstimate);
            await using var hold = await meter.HoldAsync(workspace, null, estimate, $"embed:{snapshot.Id}:{attempt:N}:{batch}", cancellationToken);
            if (hold is null)
                return;
            EmbeddingResult result;
            try
            {
                result = await embeddings.EmbedAsync(part.Select(c => c.Input).ToList(), source!.Name, cancellationToken);
            }
            catch (EmbeddingException ex)
            {
                // The provider answered, unusably: it's tried again later.
                await FailAsync(snapshot, workspace, used, failures + 1, ex, cancellationToken);
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status && (int)status is >= 400 and < 500 and not 408 and not 429)
            {
                // The provider refused the request (a model that won't take the size, a bad key): asking again at once
                // gets the same answer.
                await FailAsync(snapshot, workspace, used, failures + 1, ex, cancellationToken);
                return;
            }
            hold.Use(result.Tokens);
            used += result.Tokens > 0 ? result.Tokens : estimate;
            vectors.AddRange(result.Vectors);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var rows = chunks.Select((c, i) => new SourceChunk(
            snapshot.SourceId, snapshot.Id, workspace, c.Index, c.Start, c.Text, c.TokenEstimate, embeddings.Model, vectors[i], now)).ToList();
        await store.SaveAsync(new SnapshotEmbedding(
            snapshot.Id, snapshot.SourceId, workspace, SnapshotEmbeddingStatus.Embedded, embeddings.Model, embeddings.Dimensions, rows.Count, used, now),
            rows, cancellationToken);
        logger.LogInformation("Embedded snapshot {SnapshotId}: {Chunks} chunks, {Tokens} tokens with {Model}", snapshot.Id, rows.Count, used,
            embeddings.Model);
    }

    public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken)
    {
        var snapshot = await snapshots.GetByIdAsync(job.TargetId, cancellationToken);
        var source = snapshot is null ? null : await sources.GetByIdAsync(snapshot.SourceId, cancellationToken);
        return source is null ? null : (await projects.GetByIdAsync(source.ProjectId, cancellationToken))?.WorkspaceId;
    }

    private async Task FailAsync(SourceSnapshot snapshot, Guid workspaceId, long tokens, int failures, Exception error, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var retryAt = now + RetryDelay(failures);
        logger.LogWarning("Embedding snapshot {SnapshotId} with {Model} failed ({Failures} in a row): {Reason}. Runs use excerpts for it; " +
                          "it is tried again after {RetryAt:o}", snapshot.Id, embeddings.Model, failures, error.Message, retryAt);
        await store.SaveAsync(SnapshotEmbedding.Failed(snapshot.Id, snapshot.SourceId, workspaceId, embeddings.Model, embeddings.Dimensions, tokens,
            failures, retryAt, now), [], cancellationToken);
    }

    private Task MarkAsync(SourceSnapshot snapshot, Guid workspaceId, SnapshotEmbeddingStatus status, CancellationToken cancellationToken) =>
        store.SaveAsync(new SnapshotEmbedding(snapshot.Id, snapshot.SourceId, workspaceId, status, embeddings.Model, embeddings.Dimensions, 0, 0,
            time.GetUtcNow().UtcDateTime), [], cancellationToken);
}
