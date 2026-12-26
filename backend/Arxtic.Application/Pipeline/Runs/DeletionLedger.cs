using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// How much a direct patch may remove, given what earlier ones removed since a person last reviewed the section
/// (<see cref="Allowance"/>), and whether the ledger tightened it.
/// </summary>
/// <param name="Share">The patch's <c>maxDeletionShare</c>.</param>
/// <param name="Threshold"><c>LiveSections:AutoDeleteThreshold</c>.</param>
/// <param name="CurrentWords">The section's visible words when the run read it.</param>
/// <param name="Tracked">The section has a ledger (a direct patch went in since its last review).</param>
public sealed record DeletionAllowance(double Share, double Threshold, int CurrentWords, bool Tracked)
{
    /// <summary>Earlier direct patches used some of the threshold: a refusal is a <c>CumulativeDeletion</c>.</summary>
    public bool Tightened => Share < Threshold;
}

/// <summary>
/// The cumulative-deletion guardrail (CONTRACTS C25.3). Each direct patch of a section carries
/// <c>maxDeletionShare = clamp((AutoDeleteThreshold × baseline − deleted) / currentWords, 0, AutoDeleteThreshold)</c>,
/// where <c>baseline</c> is the section's visible words when its ledger started and <c>deleted</c> what direct patches
/// removed since, as the collab service measured them (<see cref="CollabPatchResult.Deletion"/>). The collab service's
/// existing check refuses more, and the run sends the patch as a suggestion flagged <c>CumulativeDeletion</c>. So three
/// runs that each remove 30% of a section: the second becomes a suggestion.
/// <para>
/// A review resets it (<see cref="ResetAsync"/>): a person accepting or rejecting a suggestion in the section, a
/// settings change, Resume; and the guardrail's person-edit check, which starts it again from the words the section
/// showed before the patch (<see cref="RecordAsync"/>). A section without one starts from its visible words at the run
/// of its first direct patch, as the collab service counts them; the share a patch is sent with divides by the words
/// the run read, counted as <see cref="SectionWords"/> counts them (an estimate of the same).
/// </para>
/// <para>
/// A document has one too, for agents' direct changes outside live sections (document scope, C26.3): the same rule over
/// its top-level blocks outside live sections, reset when a person accepts or rejects a suggestion there. A person's own
/// edits don't reset either ledger.
/// </para>
/// </summary>
public sealed class DeletionLedger(
    ISectionDeletionLedgerRepository ledgers,
    IDocumentDeletionLedgerRepository documentLedgers,
    IOptions<LiveSectionsOptions> options,
    TimeProvider time,
    ILogger<DeletionLedger> logger)
{
    /// <summary>What the section's next direct patch may remove, from the blocks the run read.</summary>
    public async Task<DeletionAllowance> AllowanceAsync(Guid sectionId, IReadOnlyList<SectionBlock> blocks, CancellationToken cancellationToken)
    {
        var threshold = options.Value.AutoDeleteThreshold;
        var current = SectionWords.Count(blocks);
        var ledger = await ledgers.GetAsync(sectionId, cancellationToken);
        return ledger is null
            ? new DeletionAllowance(threshold, threshold, current, Tracked: false)
            : new DeletionAllowance(ledger.MaxDeletionShare(threshold, current), threshold, current, Tracked: true);
    }

    /// <summary>
    /// A direct patch went in: what it removed is added to the ledger, or the ledger starts with it. When the run met a
    /// block a person changed since it read it (<paramref name="personEdited"/>), that is a review: the ledger starts
    /// again from the words the section showed just before the patch.
    /// </summary>
    public async Task RecordAsync(
        Guid sectionId, DeletionAllowance allowance, CollabDeletion? deletion, bool personEdited, CancellationToken cancellationToken)
    {
        if (deletion is null)
        {
            // A collab service that doesn't measure: nothing to add (it still refuses past the share it was sent).
            logger.LogWarning("The collab service didn't say what the direct patch of section {SectionId} removed", sectionId);
            return;
        }
        // The baseline is the collab service's count of the words the section showed before the patch: the same measure
        // as what it says the patch removed.
        var now = time.GetUtcNow().UtcDateTime;
        if (allowance.Tracked && !personEdited)
            await ledgers.AddDeletedAsync(sectionId, deletion.RemovedWords, now, cancellationToken);
        else
            await ledgers.StartAsync(sectionId, deletion.TotalWords, deletion.RemovedWords, now, cancellationToken);
    }

    /// <summary>People reviewed these sections: what direct patches removed before no longer counts.</summary>
    public Task ResetAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken) =>
        ledgers.ResetAsync(sectionIds, cancellationToken);

    /// <summary>What the next direct patch outside the document's live sections may remove, from those blocks as read.</summary>
    public async Task<DeletionAllowance> DocumentAllowanceAsync(Guid documentId, IReadOnlyList<SectionBlock> blocks, CancellationToken cancellationToken)
    {
        var threshold = options.Value.AutoDeleteThreshold;
        var current = SectionWords.Count(blocks);
        var ledger = await documentLedgers.GetAsync(documentId, cancellationToken);
        return ledger is null
            ? new DeletionAllowance(threshold, threshold, current, Tracked: false)
            : new DeletionAllowance(ledger.MaxDeletionShare(threshold, current), threshold, current, Tracked: true);
    }

    /// <summary>A direct patch outside live sections went in: what it removed is added to the document's ledger, or starts it.</summary>
    public async Task RecordDocumentAsync(Guid documentId, DeletionAllowance allowance, CollabDeletion? deletion, CancellationToken cancellationToken)
    {
        if (deletion is null)
        {
            logger.LogWarning("The collab service didn't say what the direct patch of document {DocumentId} removed", documentId);
            return;
        }
        var now = time.GetUtcNow().UtcDateTime;
        if (allowance.Tracked)
            await documentLedgers.AddDeletedAsync(documentId, deletion.RemovedWords, now, cancellationToken);
        else
            await documentLedgers.StartAsync(documentId, deletion.TotalWords, deletion.RemovedWords, now, cancellationToken);
    }

    /// <summary>A person reviewed the document outside its live sections, or it is gone.</summary>
    public Task ResetDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        documentLedgers.ResetAsync(documentId, cancellationToken);
}
