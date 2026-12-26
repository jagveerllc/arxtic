using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A file uploaded to a workspace, such as an image in a document. The bytes are in <see cref="Bytes"/> with the
/// <c>database</c> storage provider, or in an object store under <see cref="StorageKey"/> with <c>s3</c>.
/// </summary>
public class DocumentFile
{
    public const int MaxNameLength = 200;

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }

    /// <summary>The document the file was uploaded for; it is deleted with it. Null for workspace files.</summary>
    public Guid? DocumentId { get; private set; }

    public string Name { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public long SizeBytes { get; private set; }
    public string? StorageKey { get; private set; }
    public byte[]? Bytes { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }

    private DocumentFile() { } // For EF Core

    /// <summary>A new file; store its bytes with <see cref="StoreInRow"/> or <see cref="StoreAt"/> before saving.</summary>
    public DocumentFile(Guid workspaceId, Guid? documentId, string name, string contentType, long sizeBytes, Guid createdByUserId, Guid? id = null)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (documentId == Guid.Empty)
            throw new ArgumentException("Document id can't be empty", nameof(documentId));
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
            throw new RuleException(400, $"File name must be 1 to {MaxNameLength} characters");
        if (string.IsNullOrWhiteSpace(contentType))
            throw new RuleException(400, "Content type is required");
        if (sizeBytes < 0)
            throw new RuleException(400, "Size can't be negative");
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));

        Id = id ?? Guid.NewGuid();
        WorkspaceId = workspaceId;
        DocumentId = documentId;
        Name = name;
        ContentType = contentType;
        SizeBytes = sizeBytes;
        CreatedByUserId = createdByUserId;
        CreatedAt = DateTime.UtcNow;
    }

    /// <summary>The <c>database</c> provider: the bytes live in this row.</summary>
    public void StoreInRow(byte[] bytes)
    {
        Bytes = bytes;
        StorageKey = null;
    }

    /// <summary>An object store: the bytes live under <paramref name="storageKey"/>.</summary>
    public void StoreAt(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
            throw new RuleException(400, "Storage key is required");
        StorageKey = storageKey;
        Bytes = null;
    }

    /// <summary>Images are shown inline; anything else is only ever downloaded.</summary>
    public bool IsImage => ContentType.StartsWith("image/", StringComparison.Ordinal);
}
