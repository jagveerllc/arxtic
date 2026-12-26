using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

public sealed class DocumentFileRepository(DocumentsDbContext db) : IDocumentFileRepository
{
    public Task<DocumentFile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

    public async Task<IReadOnlyList<string>> ListStorageKeysByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.Files.AsNoTracking()
            .Where(f => f.DocumentId == documentId && f.StorageKey != null)
            .Select(f => f.StorageKey!)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentFileInfo>> ListInfoAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return [];
        var list = ids.Distinct().ToList();
        return await db.Files.AsNoTracking().Where(f => list.Contains(f.Id))
            .Select(f => new DocumentFileInfo(f.Id, f.WorkspaceId, f.DocumentId, f.ContentType, f.SizeBytes))
            .ToListAsync(cancellationToken);
    }

    public async Task<long> TotalBytesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.Files.Where(f => f.WorkspaceId == workspaceId).SumAsync(f => (long?)f.SizeBytes, cancellationToken) ?? 0;

    public async Task AddAsync(DocumentFile file, CancellationToken cancellationToken = default) =>
        await db.Files.AddAsync(file, cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => db.SaveChangesAsync(cancellationToken);
}
