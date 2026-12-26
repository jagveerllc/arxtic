using Arxtic.Application.Documents.Search;
using Arxtic.Application.Retrieval;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Retrieval;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// The embedded passages of documents (CONTRACTS C43.5). A search reads those of every document it may show and scores
/// each: a workspace of 1,000 documents has about 5 MB of them.
/// </summary>
public sealed class PassageStore(DocumentsDbContext db) : IPassageStore
{
    public async Task<IReadOnlyList<Guid>> ListWorkspacesDueAsync(string model, int dims, DateTime now, CancellationToken cancellationToken) =>
        await Due(model, dims, now)
            .GroupBy(d => d.WorkspaceId)
            .OrderByDescending(g => g.Max(d => d.ChangedAt))
            .Select(g => g.Key)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DuePassages>> ListDueAsync(
        Guid workspaceId, string model, int dims, DateTime now, int limit, CancellationToken cancellationToken) =>
        await Due(model, dims, now)
            .Where(d => d.WorkspaceId == workspaceId)
            .OrderByDescending(d => d.ChangedAt).ThenBy(d => d.DocumentId)
            .Take(limit)
            .Select(d => new DuePassages(d.DocumentId, d.ChangedAt))
            .ToListAsync(cancellationToken);

    private IQueryable<DueRow> Due(string model, int dims, DateTime now)
    {
        var settled = now - DocumentEmbeddingSweep.Settled;
        return
            from document in db.Documents
            where document.DeletedAt == null
            join projection in db.Projections on document.Id equals projection.DocumentId
            join embedding in db.Embeddings on document.Id equals embedding.DocumentId into embeddings
            from embedding in embeddings.DefaultIfEmpty()
            let changedAt = document.UpdatedAt > projection.UpdatedAt ? document.UpdatedAt : projection.UpdatedAt
            where changedAt <= settled
                  && (embedding == null
                      || (embedding.RetryAt == null
                          ? embedding.ChangedAt != changedAt || embedding.Model != model || embedding.Dims != dims
                          : embedding.RetryAt <= now))
            select new DueRow { WorkspaceId = document.WorkspaceId, DocumentId = document.Id, ChangedAt = changedAt };
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> ListEmbeddingsAsync(
        Guid documentId, string model, int dims, CancellationToken cancellationToken)
    {
        var known = await Passages(model, dims).Where(p => p.DocumentId == documentId)
            .Select(p => new { p.Hash, p.Embedding }).ToListAsync(cancellationToken);
        return known.DistinctBy(p => p.Hash).ToDictionary(p => p.Hash, p => p.Embedding);
    }

    public async Task SaveAsync(DocumentEmbedding embedding, IReadOnlyList<DocumentPassage> passages, CancellationToken cancellationToken)
    {
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Passages.Where(p => p.DocumentId == embedding.DocumentId).ExecuteDeleteAsync(cancellationToken);
            await db.Embeddings.Where(e => e.DocumentId == embedding.DocumentId).ExecuteDeleteAsync(cancellationToken);
            db.Embeddings.Add(embedding);
            db.Passages.AddRange(passages);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
        });
    }

    public async Task<bool> TryTakeAsync(DocumentEmbedding embedding, DateTime now, DateTime until, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO document_embeddings AS e (document_id, model, dims, changed_at, failures, retry_at)
            SELECT d.id, {embedding.Model}, {embedding.Dims}, {embedding.ChangedAt}, 0, {until} FROM documents AS d WHERE d.id = {embedding.DocumentId}
            ON CONFLICT (document_id) DO UPDATE SET retry_at = excluded.retry_at WHERE e.retry_at IS NULL OR e.retry_at <= {now}
            """, cancellationToken) == 1;

    public async Task PutOffAsync(DocumentEmbedding embedding, DateTime now, CancellationToken cancellationToken)
    {
        var row = await db.Embeddings.FirstOrDefaultAsync(e => e.DocumentId == embedding.DocumentId, cancellationToken)
                  ?? db.Embeddings.Add(embedding).Entity;
        row.Fail(now + EmbedSnapshotJobHandler.RetryDelay(row.Failures + 1));
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PassageMatch>> NearestAsync(
        SearchScope scope, string model, byte[] query, double minSimilarity, int limit, CancellationToken cancellationToken)
    {
        if (limit <= 0)
            return [];
        var passages = Passages(model, query.Length)
            .Join(db.Documents.In(scope), p => p.DocumentId, d => d.Id, (p, _) => new { p.DocumentId, p.Index, p.BlockIds, p.Embedding })
            .OrderBy(p => p.DocumentId).ThenBy(p => p.Index);

        // Score one document at a time, keeping its passages together. On ties the lower id wins.
        var best = new PriorityQueue<List<PassageMatch>, (double Score, Guid Id)>(
            Comparer<(double Score, Guid Id)>.Create((a, b) => a.Score == b.Score ? b.Id.CompareTo(a.Id) : a.Score.CompareTo(b.Score)));
        List<PassageMatch> current = [];
        void FinishDocument()
        {
            if (current.Count == 0)
                return;
            best.Enqueue(current, (current.Max(p => p.Score), current[0].DocumentId));
            if (best.Count > limit)
                best.Dequeue();
            current = [];
        }

        await foreach (var passage in passages.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var score = PackedVector.Similarity(passage.Embedding, query);
            if (score < minSimilarity)
                continue;
            if (current.Count > 0 && current[0].DocumentId != passage.DocumentId)
                FinishDocument();
            if (current.Count < DocumentPassages.Max)
                current.Add(new PassageMatch(passage.DocumentId, passage.BlockIds, score));
        }
        FinishDocument();
        return best.UnorderedItems.SelectMany(item => item.Element).ToList();
    }

    /// <summary>The passages embedded with this model: vectors of two models can't be compared.</summary>
    private IQueryable<DocumentPassage> Passages(string model, int dims) =>
        db.Passages.AsNoTracking().Where(p => db.Embeddings.Any(e => e.DocumentId == p.DocumentId && e.Model == model && e.Dims == dims));

    private sealed class DueRow
    {
        public Guid WorkspaceId { get; init; }
        public Guid DocumentId { get; init; }
        public DateTime ChangedAt { get; init; }
    }
}
