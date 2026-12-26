namespace Arxtic.Domain.Documents;

/// <summary>
/// That a document can be found by what it means (CONTRACTS C43.5): the model its passages were embedded with, and the
/// change they were made from. Once embedding it failed, when to try again.
/// </summary>
public sealed class DocumentEmbedding
{
    public Guid DocumentId { get; private set; }
    public string Model { get; private set; } = string.Empty;
    public int Dims { get; private set; }

    /// <summary>When the document had last changed, its title or its text.</summary>
    public DateTime ChangedAt { get; private set; }

    /// <summary>Failures in a row.</summary>
    public int Failures { get; private set; }

    /// <summary>After a failure, when to try again; null when the passages are those of <see cref="ChangedAt"/>.</summary>
    public DateTime? RetryAt { get; private set; }

    private DocumentEmbedding() { } // For EF Core

    public DocumentEmbedding(Guid documentId, string model, int dims, DateTime changedAt)
    {
        DocumentId = documentId;
        Model = model;
        Dims = dims;
        ChangedAt = changedAt;
    }

    /// <summary>It couldn't be embedded. Passages it has from before stay.</summary>
    public void Fail(DateTime retryAt)
    {
        Failures++;
        RetryAt = retryAt;
    }
}

/// <summary>
/// An embedded part of a document: the blocks it covers and the embedding (<see cref="Retrieval.PackedVector"/>), not the
/// text, which is read from the document when it is shown.
/// </summary>
public sealed class DocumentPassage
{
    public Guid DocumentId { get; private set; }
    public int Index { get; private set; }

    /// <summary>The SHA-256 of the text that was embedded, with the document's title.</summary>
    public string Hash { get; private set; } = string.Empty;

    public string[] BlockIds { get; private set; } = [];
    public byte[] Embedding { get; private set; } = [];

    private DocumentPassage() { } // For EF Core

    public DocumentPassage(Guid documentId, int index, string hash, IEnumerable<string> blockIds, byte[] embedding)
    {
        DocumentId = documentId;
        Index = index;
        Hash = hash;
        BlockIds = blockIds.ToArray();
        Embedding = embedding;
    }
}
