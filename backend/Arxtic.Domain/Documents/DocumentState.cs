namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's Yjs state. The collab service writes it; the API never reads it and deletes it with the document.
/// </summary>
public class DocumentState
{
    public Guid DocumentId { get; private set; }
    public byte[] State { get; private set; } = [];
    public DateTime UpdatedAt { get; private set; }

    private DocumentState() { } // For EF Core
}
