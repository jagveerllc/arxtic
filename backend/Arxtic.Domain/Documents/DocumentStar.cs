namespace Arxtic.Domain.Documents;

/// <summary>
/// A document a person starred (CONTRACTS C12.1): theirs alone, kept while the document exists (in the trash too, so
/// restoring it brings the star back), and shown only while they are a member of its workspace.
/// </summary>
public class DocumentStar
{
    /// <summary>The most documents one person stars in one workspace.</summary>
    public const int MaxPerWorkspace = 200;

    public Guid UserId { get; private set; }
    public Guid DocumentId { get; private set; }

    /// <summary>The document's workspace, kept here so a person's list in one workspace is one index scan.</summary>
    public Guid WorkspaceId { get; private set; }

    public DateTime StarredAt { get; private set; }

    private DocumentStar() { } // For EF Core

    public DocumentStar(Guid userId, Guid documentId, Guid workspaceId, DateTime starredAt)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("User id is required", nameof(userId));
        if (documentId == Guid.Empty)
            throw new ArgumentException("Document id is required", nameof(documentId));
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));

        UserId = userId;
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        StarredAt = starredAt;
    }
}
