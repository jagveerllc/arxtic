namespace Arxtic.Domain.Pipeline;

/// <summary>
/// What agents' direct changes outside live sections (document scope) have removed from a document since a person last
/// reviewed it there (CONTRACTS C25.3, C26.3): of the <see cref="BaselineWords"/> words its top-level blocks outside live
/// sections showed then, <see cref="DeletedWords"/> went through direct patches. The same rule as a section's
/// (<see cref="SectionDeletionLedger"/>): a person accepting or rejecting a suggestion outside live sections deletes the
/// row, and the next direct patch starts a new one.
/// </summary>
public class DocumentDeletionLedger
{
    public Guid DocumentId { get; private set; }
    public int BaselineWords { get; private set; }
    public int DeletedWords { get; private set; }

    /// <summary>When the ledger started: the first direct patch after a review.</summary>
    public DateTime Since { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    private DocumentDeletionLedger() { } // For EF Core

    public DocumentDeletionLedger(Guid documentId, int baselineWords, int deletedWords, DateTime now)
    {
        if (documentId == Guid.Empty)
            throw new ArgumentException("Document id is required", nameof(documentId));
        DocumentId = documentId;
        BaselineWords = Math.Max(0, baselineWords);
        DeletedWords = Math.Max(0, deletedWords);
        Since = now;
        UpdatedAt = now;
    }

    /// <inheritdoc cref="SectionDeletionLedger.MaxDeletionShare(double, int)"/>
    public double MaxDeletionShare(double threshold, int currentWords) =>
        SectionDeletionLedger.MaxDeletionShare(threshold, BaselineWords, DeletedWords, currentWords);
}

/// <summary>The documents' deletion ledgers. Every write takes effect at once (no save), as the sections' do.</summary>
public interface IDocumentDeletionLedgerRepository
{
    /// <summary>The document's ledger, or null when it has none (no direct patch yet, or a review reset it). Not tracked.</summary>
    Task<DocumentDeletionLedger?> GetAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>Starts the document's ledger at these counts, replacing the one it has.</summary>
    Task StartAsync(Guid documentId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="removedWords"/> to the document's ledger; nothing when it has none (a review reset it meanwhile).</summary>
    Task AddDeletedAsync(Guid documentId, int removedWords, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Deletes the document's ledger: a person reviewed it, or the document is gone.</summary>
    Task ResetAsync(Guid documentId, CancellationToken cancellationToken = default);
}
