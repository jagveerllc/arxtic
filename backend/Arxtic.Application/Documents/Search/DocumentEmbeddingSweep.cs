using System.Net.Http;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// Embeds the passages of documents that changed (CONTRACTS C43.5), so that <see cref="RelatedDocuments"/> finds them, in
/// workspaces with AI. Only what a document didn't say before is sent, on the usage of whoever edited it last
/// (<see cref="EmbeddingMeter"/>), and a workspace's calls are capped (<see cref="ModelCallCaps"/>). One worker takes a
/// document at a time. When there is no usage left the document is put off, and search finds it by its words until then.
/// A failure puts it off too, costs nothing and ends the round.
/// </summary>
public sealed class DocumentEmbeddingSweep(
    IPassageStore passages,
    DocumentReader reader,
    IEmbeddingClient embeddings,
    IWorkspaceRepository workspaces,
    ModelCallCaps calls,
    EmbeddingMeter meter,
    IOptions<RetrievalOptions> options,
    IOptions<AiOptions> ai,
    TimeProvider time,
    ILogger<DocumentEmbeddingSweep> logger) : IScheduledSweep
{
    /// <summary>How long a document has to be left alone first, so that typing isn't embedded sentence by sentence.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(30);

    /// <summary>How long a worker has for a document it took, before it is due again.</summary>
    private static readonly TimeSpan Taken = TimeSpan.FromMinutes(5);

    /// <summary>No document is begun after this: the other sweeps wait for this one.</summary>
    private static readonly TimeSpan Round = TimeSpan.FromSeconds(20);

    private const int DocumentsPerWorkspace = 50;

    public string Name => "document passages";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.IsActive(ai.Value))
            return;
        var start = time.GetTimestamp();
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var workspaceId in await passages.ListWorkspacesDueAsync(embeddings.Model, embeddings.Dimensions, now, cancellationToken))
        {
            if (await workspaces.GetByIdAsync(workspaceId, cancellationToken) is not { IsDeleted: false } workspace
                || !workspace.PlanAt(time).HasFeature(EntitlementKeys.Features.Ai))
                continue;
            foreach (var due in await passages.ListDueAsync(
                         workspaceId, embeddings.Model, embeddings.Dimensions, now, DocumentsPerWorkspace, cancellationToken))
            {
                if (await calls.ReachedAsync(workspace, ModelCaller.Search, cancellationToken))
                    break;
                if (time.GetElapsedTime(start) > Round)
                    return;
                var outcome = await EmbedAsync(workspace, due, cancellationToken);
                if (outcome == Outcome.Failed)
                    return;
                if (outcome == Outcome.NoUsage)
                    break;
            }
        }
    }

    private enum Outcome { Done, NoUsage, Failed }

    private async Task<Outcome> EmbedAsync(Workspace workspace, DuePassages due, CancellationToken cancellationToken)
    {
        var embedding = new DocumentEmbedding(due.DocumentId, embeddings.Model, embeddings.Dimensions, due.ChangedAt);
        var now = time.GetUtcNow().UtcDateTime;
        if (!await passages.TryTakeAsync(embedding, now, now + Taken, cancellationToken))
            return Outcome.Done;
        var document = await reader.ReadAsync(due.DocumentId, cancellationToken);
        var parts = document is null ? [] : DocumentPassages.Split(document);
        var known = new Dictionary<string, byte[]>(
            await passages.ListEmbeddingsAsync(due.DocumentId, embeddings.Model, embeddings.Dimensions, cancellationToken));
        var added = parts.Where(p => !known.ContainsKey(p.Hash)).DistinctBy(p => p.Hash).ToList();
        await using var hold = added.Count == 0
            ? null
            : await meter.HoldAsync(
                workspace.Id, document!.EditedBy, added.Sum(p => AiTokenEstimate.Of(p.Text.Length)), $"document:{due.DocumentId}:{Guid.NewGuid():N}",
                cancellationToken);
        if (added.Count > 0 && hold is null)
        {
            await passages.PutOffAsync(embedding, time.GetUtcNow().UtcDateTime, cancellationToken);
            return Outcome.NoUsage;
        }
        long used = 0;
        try
        {
            foreach (var batch in added.Chunk(IEmbeddingClient.MaxInputs))
            {
                if (!await calls.TryCountAsync(workspace, ModelCaller.Search, cancellationToken))
                {
                    await passages.PutOffAsync(embedding, time.GetUtcNow().UtcDateTime, cancellationToken);
                    return Outcome.NoUsage;
                }
                var result = await embeddings.EmbedAsync(batch.Select(p => p.Text).ToList(), document!.Title, cancellationToken);
                used += result.Tokens;
                for (var i = 0; i < batch.Length; i++)
                    known[batch[i].Hash] = result.Vectors[i];
            }
        }
        catch (Exception ex) when (ex is EmbeddingException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Embedding document {DocumentId} with {Model} failed: {Reason}", due.DocumentId, embeddings.Model, ex.Message);
            await passages.PutOffAsync(embedding, time.GetUtcNow().UtcDateTime, cancellationToken);
            return Outcome.Failed;
        }
        await passages.SaveAsync(
            embedding, parts.Select((p, i) => new DocumentPassage(due.DocumentId, i, p.Hash, p.Blocks, known[p.Hash])).ToList(), cancellationToken);
        hold?.Use(used);
        return Outcome.Done;
    }
}
