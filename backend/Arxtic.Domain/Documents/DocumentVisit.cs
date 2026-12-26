namespace Arxtic.Domain.Documents;

/// <summary>
/// When a person last opened a document in the editor (CONTRACTS C12.1): one row per person and document, moved forward
/// by each visit. Only a person's <see cref="KeptPerWorkspace"/> latest in each workspace are kept.
/// </summary>
public class DocumentVisit
{
    /// <summary>The visits kept per person and workspace; older ones are dropped when a new one is recorded.</summary>
    public const int KeptPerWorkspace = 100;

    public Guid UserId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public DateTime VisitedAt { get; private set; }

    private DocumentVisit() { } // For EF Core

    public DocumentVisit(Guid userId, Guid documentId, Guid workspaceId, DateTime visitedAt)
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
        VisitedAt = visitedAt;
    }
}
