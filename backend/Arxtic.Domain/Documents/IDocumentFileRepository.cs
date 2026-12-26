namespace Arxtic.Domain.Documents;

/// <summary>A file's metadata, without its bytes.</summary>
public sealed record DocumentFileInfo(Guid Id, Guid WorkspaceId, Guid? DocumentId, string ContentType, long SizeBytes)
{
    public static DocumentFileInfo Of(DocumentFile file) => new(file.Id, file.WorkspaceId, file.DocumentId, file.ContentType, file.SizeBytes);
}

public interface IDocumentFileRepository
{
    /// <summary>The file with its bytes when they are in the row.</summary>
    Task<DocumentFile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The object-store keys of a document's files, to delete the objects with the document.</summary>
    Task<IReadOnlyList<string>> ListStorageKeysByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The metadata of the files with these ids that exist.</summary>
    Task<IReadOnlyList<DocumentFileInfo>> ListInfoAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>The bytes of every file the workspace holds (its documents' files, those in the trash included).</summary>
    Task<long> TotalBytesAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task AddAsync(DocumentFile file, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
