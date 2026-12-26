using Arxtic.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>Reads <c>document_versions</c>; lists leave out the state and content columns.</summary>
public sealed class DocumentVersionRepository(DocumentsDbContext db) : IDocumentVersionRepository
{
    public async Task<IReadOnlyList<DocumentVersionInfo>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await Infos(db.Versions.AsNoTracking().Where(v => v.DocumentId == documentId).OrderByDescending(v => v.Number))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentVersionSummary>> ListSummariesAsync(
        Guid documentId, int? beforeNumber, int limit, CancellationToken cancellationToken = default) =>
        await db.Versions.AsNoTracking()
            .Where(v => v.DocumentId == documentId && (beforeNumber == null || v.Number < beforeNumber))
            .OrderByDescending(v => v.Number).Take(limit)
            .Select(v => new DocumentVersionSummary(v.Id, v.Number, v.CreatedAt, v.Reason, v.Name))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DocumentVersionInfo>> ListReportsAsync(Guid documentId, int limit, CancellationToken cancellationToken = default) =>
        await Infos(db.Versions.AsNoTracking()
                .Where(v => v.DocumentId == documentId && v.Reason == DocumentVersionReason.Report)
                .OrderByDescending(v => v.Number).Take(limit))
            .ToListAsync(cancellationToken);

    public Task<DocumentVersionInfo?> GetAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default) =>
        Infos(db.Versions.AsNoTracking().Where(v => v.DocumentId == documentId && v.Id == versionId))
            .FirstOrDefaultAsync(cancellationToken);

    public Task<DocumentVersionContent?> GetContentAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default) =>
        db.Versions.AsNoTracking()
            .Where(v => v.DocumentId == documentId && v.Id == versionId)
            .Select(v => new DocumentVersionContent(
                new DocumentVersionInfo(v.Id, v.DocumentId, v.Number, v.Reason, v.Name, v.Summary, v.EditorUserIds, v.SuggestionId, v.CreatedAt),
                v.ContentJson,
                v.Markdown))
            .FirstOrDefaultAsync(cancellationToken);

    public Task<int> PruneAsync(DateTime createdBefore, int keepLatest, CancellationToken cancellationToken = default)
    {
        var before = DateTime.SpecifyKind(createdBefore, DateTimeKind.Utc);
        // Numbers only grow (the collab service numbers a new one max + 1), so the latest are the highest.
        return db.Versions
            .Where(v => v.CreatedAt < before && v.Name == null
                && v.Number <= db.Versions.Where(w => w.DocumentId == v.DocumentId).Max(w => w.Number) - keepLatest)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private static IQueryable<DocumentVersionInfo> Infos(IQueryable<DocumentVersion> versions) =>
        versions.Select(v => new DocumentVersionInfo(
            v.Id, v.DocumentId, v.Number, v.Reason, v.Name, v.Summary, v.EditorUserIds, v.SuggestionId, v.CreatedAt));
}
