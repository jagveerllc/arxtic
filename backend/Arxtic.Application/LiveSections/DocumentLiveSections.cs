using Arxtic.Application.Pipeline.Services;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections;

/// <summary>What the documents code needs from live sections: counts for document lists, and deleting a document's.</summary>
public interface IDocumentLiveSections
{
    /// <summary>Pending suggestions and stale sections per document (documents without any are left out).</summary>
    Task<IReadOnlyDictionary<Guid, DocumentSectionCounts>> CountsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the document's sections, suggestions, runs and jobs, its comment threads and mentions, and its deletion
    /// ledger, for a permanent document delete.
    /// </summary>
    Task DeleteForDocumentAsync(Guid documentId, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IDocumentLiveSections"/>, and the clean-up a deleted section needs: its jobs and runs.
/// </summary>
public sealed class DocumentLiveSections(
    ILiveSectionRepository sections,
    ISectionRunRepository runs,
    IUpdateJobRepository jobs,
    Domain.Collaboration.ICommentRepository comments,
    IDocumentDeletionLedgerRepository documentLedgers,
    ILogger<DocumentLiveSections> logger) : IDocumentLiveSections
{
    public Task<IReadOnlyDictionary<Guid, DocumentSectionCounts>> CountsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken) =>
        sections.CountByDocumentsAsync(documentIds, cancellationToken);

    public async Task DeleteForDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        // Until jobs and runs are gone, the section rows are the durable list of cleanup targets.
        var targets = await sections.ListByDocumentAsync(documentId, cancellationToken);
        await DeleteJobsAndRunsAsync(targets.Select(s => s.Id).ToArray(), cancellationToken);
        await jobs.DeleteByTargetAsync(documentId, cancellationToken);
        var deleted = await sections.DeleteByDocumentAsync(documentId, cancellationToken);
        await comments.DeleteByDocumentAsync(documentId, cancellationToken);
        await documentLedgers.ResetAsync(documentId, cancellationToken);
        if (deleted.Count > 0)
            logger.LogInformation("Deleted {Count} live sections of document {DocumentId}", deleted.Count, documentId);
    }

    /// <summary>Deletes the sections' jobs, giving back any usage they hold, and their runs.</summary>
    public async Task DeleteJobsAndRunsAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken)
    {
        foreach (var sectionId in sectionIds)
        {
            await jobs.DeleteByTargetAsync(sectionId, cancellationToken);
        }
        await runs.DeleteBySectionsAsync(sectionIds, cancellationToken);
    }
}
