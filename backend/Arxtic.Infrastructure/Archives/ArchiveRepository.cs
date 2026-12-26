using Arxtic.Domain.Archives;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Archives;

public sealed class ArchiveRepository(ArchivesDbContext db) : IArchiveRepository
{
    public async Task AddAsync(Archive archive, CancellationToken cancellationToken = default) =>
        await db.Archives.AddAsync(archive, cancellationToken);

    public Task<Archive?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Archives.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Archive>> ListByRequesterAsync(Guid workspaceId, Guid userId, int limit, CancellationToken cancellationToken = default) =>
        await db.Archives.AsNoTracking()
            .Where(x => x.WorkspaceId == workspaceId && x.RequestedByUserId == userId)
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public Task<int> CountActiveAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        db.Archives.CountAsync(x => x.WorkspaceId == workspaceId && (x.Status == ArchiveStatus.Queued || x.Status == ArchiveStatus.Running), cancellationToken);

    public async Task<IReadOnlyList<Archive>> ListExpiredAsync(DateTime nowUtc, int limit, CancellationToken cancellationToken = default) =>
        await db.Archives.Where(x => x.ExpiresAt <= nowUtc).OrderBy(x => x.ExpiresAt).ThenBy(x => x.Id).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Archive>> ListForErasureAsync(Guid userId, IReadOnlyCollection<Guid> workspaceIds, CancellationToken cancellationToken = default)
    {
        var ids = workspaceIds.ToArray();
        return await db.Archives.Where(x => x.RequestedByUserId == userId || ids.Contains(x.WorkspaceId)).ToListAsync(cancellationToken);
    }

    public async Task AddChunkAsync(Guid archiveId, int index, byte[] data, CancellationToken cancellationToken = default)
    {
        var chunk = new ArchiveChunk { ArchiveId = archiveId, Index = index, Data = data };
        db.Chunks.Add(chunk);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // Not kept in memory: a large zip is many chunks.
            db.Entry(chunk).State = EntityState.Detached;
        }
    }

    public async Task<byte[]?> GetChunkAsync(Guid archiveId, int index, CancellationToken cancellationToken = default) =>
        await db.Chunks.AsNoTracking().Where(x => x.ArchiveId == archiveId && x.Index == index).Select(x => x.Data).FirstOrDefaultAsync(cancellationToken);

    public Task DeleteChunksAsync(Guid archiveId, CancellationToken cancellationToken = default) =>
        db.Chunks.Where(x => x.ArchiveId == archiveId).ExecuteDeleteAsync(cancellationToken);

    public void Remove(Archive archive) => db.Archives.Remove(archive);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
