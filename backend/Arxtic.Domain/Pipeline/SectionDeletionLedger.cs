namespace Arxtic.Domain.Pipeline;

/// <summary>
/// What a live section's direct changes have removed since a person last reviewed it (CONTRACTS C25.3): of the
/// <see cref="BaselineWords"/> words it showed then, <see cref="DeletedWords"/> went through direct patches. A review
/// (a person accepting or rejecting a suggestion in it, a settings change, Resume) deletes the row, and the next direct
/// patch starts a new one from the section's visible words at that run.
/// </summary>
public class SectionDeletionLedger
{
    public Guid SectionId { get; private set; }
    public int BaselineWords { get; private set; }
    public int DeletedWords { get; private set; }

    /// <summary>When the ledger started: the first direct patch after a review.</summary>
    public DateTime Since { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    private SectionDeletionLedger() { } // For EF Core

    public SectionDeletionLedger(Guid sectionId, int baselineWords, int deletedWords, DateTime now)
    {
        if (sectionId == Guid.Empty)
            throw new ArgumentException("Section id is required", nameof(sectionId));
        SectionId = sectionId;
        BaselineWords = Math.Max(0, baselineWords);
        DeletedWords = Math.Max(0, deletedWords);
        Since = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// The share of the section's <paramref name="currentWords"/> the next direct patch may remove: what is left of
    /// <paramref name="threshold"/> × <see cref="BaselineWords"/> after what earlier direct patches removed, from 0 up
    /// to the threshold itself (C25.3). A section with no words left has nothing to remove, so the threshold stands.
    /// </summary>
    public double MaxDeletionShare(double threshold, int currentWords) =>
        MaxDeletionShare(threshold, BaselineWords, DeletedWords, currentWords);

    /// <inheritdoc cref="MaxDeletionShare(double, int)"/>
    public static double MaxDeletionShare(double threshold, int baselineWords, int deletedWords, int currentWords)
    {
        if (currentWords <= 0)
            return threshold;
        var allowed = threshold * baselineWords - deletedWords;
        return Math.Clamp(allowed / currentWords, 0, threshold);
    }
}

/// <summary>The sections' deletion ledgers. Every write takes effect at once (no save), so a review always wins a race with a run.</summary>
public interface ISectionDeletionLedgerRepository
{
    /// <summary>The section's ledger, or null when it has none (no direct patch yet, or a review reset it). Not tracked.</summary>
    Task<SectionDeletionLedger?> GetAsync(Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>Starts the section's ledger at these counts, replacing the one it has.</summary>
    Task StartAsync(Guid sectionId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="removedWords"/> to the section's ledger; nothing when it has none (a review reset it meanwhile).</summary>
    Task AddDeletedAsync(Guid sectionId, int removedWords, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Deletes these sections' ledgers: a person reviewed them, or they are gone.</summary>
    Task ResetAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default);
}
