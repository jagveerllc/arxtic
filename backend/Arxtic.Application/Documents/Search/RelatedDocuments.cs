using Arxtic.Application.Entitlements;
using Arxtic.Application.Retrieval;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Search;

/// <summary>A passage that says something like what was looked for: its blocks, and how much alike (cosine).</summary>
public sealed record PassageMatch(Guid DocumentId, IReadOnlyList<string> Blocks, double Score);

/// <summary>A document whose passages have changed since they were embedded, or never were.</summary>
public sealed record DuePassages(Guid DocumentId, DateTime ChangedAt);

/// <summary>The embedded passages of documents (<see cref="DocumentEmbedding"/>, <see cref="DocumentPassage"/>).</summary>
public interface IPassageStore
{
    /// <summary>Workspaces with documents to embed, the one changed last first.</summary>
    Task<IReadOnlyList<Guid>> ListWorkspacesDueAsync(string model, int dims, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// A workspace's documents to embed, the one changed last first: outside the trash, unchanged for
    /// <see cref="DocumentEmbeddingSweep.Settled"/>, and not put off after a failure.
    /// </summary>
    Task<IReadOnlyList<DuePassages>> ListDueAsync(Guid workspaceId, string model, int dims, DateTime now, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Takes a document for one worker <paramref name="until"/> then; false when another has it. What it has from before stays.
    /// </summary>
    Task<bool> TryTakeAsync(DocumentEmbedding embedding, DateTime now, DateTime until, CancellationToken cancellationToken);

    /// <summary>The embeddings a document has from this model, by the hash of what was embedded.</summary>
    Task<IReadOnlyDictionary<string, byte[]>> ListEmbeddingsAsync(Guid documentId, string model, int dims, CancellationToken cancellationToken);

    /// <summary>Replaces what is kept about the document.</summary>
    Task SaveAsync(DocumentEmbedding embedding, IReadOnlyList<DocumentPassage> passages, CancellationToken cancellationToken);

    /// <summary>Puts the document off after a failure (<see cref="EmbedSnapshotJobHandler.RetryDelay"/>).</summary>
    Task PutOffAsync(DocumentEmbedding embedding, DateTime now, CancellationToken cancellationToken);

    /// <summary>The best <paramref name="limit"/> documents in <paramref name="scope"/> with passages at least <paramref name="minSimilarity"/> like the query.</summary>
    Task<IReadOnlyList<PassageMatch>> NearestAsync(
        SearchScope scope, string model, byte[] query, double minSimilarity, int limit, CancellationToken cancellationToken);
}

/// <summary>A document that says something like what was looked for, with the passages that do, the closest first.</summary>
public sealed record RelatedDocument(SearchMatch Match, IReadOnlyList<PassageMatch> Passages);

/// <summary>
/// Finds documents by what they mean (CONTRACTS C43.5). Nothing is looked for, and nothing leaves the server, while
/// retrieval is off, the workspace's plan lacks <c>ai</c>, or it has no usage left for it (<see cref="QueryEmbedder"/>).
/// </summary>
public sealed class RelatedDocuments(
    IPassageStore passages,
    QueryEmbedder queries,
    IEmbeddingClient embeddings,
    IDocumentRepository documents,
    IWorkspaceRepository workspaces,
    IOptions<RetrievalOptions> options,
    IOptions<AiOptions> ai,
    TimeProvider time)
{
    /// <summary>The documents of <paramref name="scope"/> closest to the query, at most <paramref name="limit"/>.</summary>
    public async Task<IReadOnlyList<RelatedDocument>> FindAsync(SearchScope scope, string query, int limit, CancellationToken cancellationToken)
    {
        if (!options.Value.IsActive(ai.Value)
            || await workspaces.GetByIdAsync(scope.WorkspaceId, cancellationToken) is not { } workspace
            || !workspace.PlanAt(time).HasFeature(EntitlementKeys.Features.Ai)
            || await queries.EmbedAsync(workspace.Id, scope.Reader, query, cancellationToken) is not { } vector)
            return [];

        var closest = (await passages.NearestAsync(scope, embeddings.Model, vector, options.Value.MinSimilarity, limit, cancellationToken))
            .GroupBy(p => p.DocumentId)
            .Select(g => g.OrderByDescending(p => p.Score).ToList())
            .OrderByDescending(g => g[0].Score).ThenBy(g => g[0].DocumentId)
            .Take(limit)
            .ToList();
        var found = (await documents.GetByIdsAsync(closest.Select(g => g[0].DocumentId).ToList(), cancellationToken)).ToDictionary(d => d.Id);
        return closest
            .Where(g => found.ContainsKey(g[0].DocumentId))
            .Select(g => (Document: found[g[0].DocumentId], Passages: g))
            .Select(g => new RelatedDocument(
                new SearchMatch(g.Document.Id, g.Document.ProjectId, g.Document.Title, string.Empty, g.Document.LastEditedAt ?? g.Document.UpdatedAt),
                g.Passages))
            .ToList();
    }
}
