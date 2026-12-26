using Arxtic.Application.Retrieval;
using Arxtic.Domain.Retrieval;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Retrieval;

/// <summary>
/// The Retrieval context's rows (C43.2). Ranking is exact: it reads the vectors of the snapshot, at most
/// <c>Retrieval:MaxChunksPerSnapshot</c>, and scores each.
/// </summary>
public sealed class SourceChunkStore(RetrievalDbContext db) : ISourceChunkStore
{
    public Task<SnapshotEmbedding?> GetEmbeddingAsync(Guid snapshotId, CancellationToken ct) =>
        db.Embeddings.AsNoTracking().FirstOrDefaultAsync(e => e.SnapshotId == snapshotId, ct);

    public async Task<IReadOnlyList<ScoredChunk>> NearestAsync(Guid snapshotId, byte[] query, int limit, CancellationToken ct)
    {
        var chunks = await db.Chunks.AsNoTracking()
            .Where(c => c.SnapshotId == snapshotId)
            .Select(c => new { c.ChunkIndex, c.StartOffset, c.Length, c.Text, c.Embedding })
            .ToListAsync(ct);
        return chunks
            .Select(c => new ScoredChunk(c.ChunkIndex, c.StartOffset, c.Length, c.Text, PackedVector.Similarity(c.Embedding, query)))
            .OrderByDescending(c => c.Score).ThenBy(c => c.ChunkIndex).Take(limit).ToList();
    }

    public async Task SaveAsync(SnapshotEmbedding embedding, IReadOnlyList<SourceChunk> chunks, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // The snapshot's own rows are replaced; the source's other snapshots' rows go (a newer one replaces them).
            await db.Chunks.Where(c => c.SourceId == embedding.SourceId || c.SnapshotId == embedding.SnapshotId).ExecuteDeleteAsync(ct);
            await db.Embeddings.Where(e => e.SourceId == embedding.SourceId || e.SnapshotId == embedding.SnapshotId).ExecuteDeleteAsync(ct);
            db.Embeddings.Add(embedding);
            db.Chunks.AddRange(chunks);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
        });
    }

    public async Task<int> PruneAsync(CancellationToken ct)
    {
        // source_snapshots is the Sources context's; Retrieval migrates after it, in the same database.
        var deleted = await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM source_chunks AS c
            WHERE NOT EXISTS (SELECT 1 FROM source_snapshots AS s WHERE s.id = c.snapshot_id)
            """, ct);
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM snapshot_embeddings AS e
            WHERE NOT EXISTS (SELECT 1 FROM source_snapshots AS s WHERE s.id = e.snapshot_id)
            """, ct);
        return deleted;
    }
}
