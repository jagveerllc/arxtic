using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents;

/// <summary>
/// Idempotent cleanup after permanent deletion is claimed, or during whole-workspace erasure.
/// Keep file keys until object deletion succeeds. The final cascade removes document-owned rows.
/// </summary>
public sealed class DocumentPurge(
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileStore fileStore,
    ICollabClient collab,
    IDocumentLiveSections liveSections,
    ILogger<DocumentPurge> logger)
{
    public async Task DeleteAsync(Document document, CancellationToken cancellationToken, bool workspaceFilesHandled = false)
    {
        await collab.TryDeleteDocumentAsync(document.Id, logger, cancellationToken);
        await liveSections.DeleteForDocumentAsync(document.Id, cancellationToken);
        if (!workspaceFilesHandled)
        {
            var storedFiles = await files.ListStorageKeysByDocumentAsync(document.Id, cancellationToken);
            await fileStore.EraseObjectsAsync(storedFiles, cancellationToken);
        }
        await documents.DeleteAsync(document, cancellationToken);
        await documents.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Deleted document {DocumentId} permanently", document.Id);
    }
}
