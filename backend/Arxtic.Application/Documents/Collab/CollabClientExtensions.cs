using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Collab;

public static class CollabClientExtensions
{
    /// <summary>
    /// Closes the document's connections after its access changed (trash, restore) at <paramref name="changedAt"/>,
    /// so editors reconnect with a fresh token, and tokens issued before the change are refused. Failures are
    /// logged, not thrown; one the collab service didn't answer is retried in the background for about two minutes
    /// (<see cref="CollabRetries"/>), with the same time, while a configured service that refused it (it doesn't have
    /// the document loaded) has no connections to close.
    /// </summary>
    public static async Task TryDisconnectAsync(
        this ICollabClient collab, Guid documentId, DateTimeOffset changedAt, CollabRetries retries, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await collab.DisconnectAsync(documentId, issuedBefore: changedAt, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is CollabUnavailableException or CollabRequestException)
        {
            var retry = CollabRetries.IsTransient(ex);
            logger.LogWarning("Couldn't disconnect the editors of document {DocumentId}{Retry}: {Message}",
                documentId, retry ? "; retrying in the background" : "", ex.Message);
            if (retry)
                retries.Retry(CollabRetries.DocumentKey(documentId), $"disconnecting the editors of document {documentId}",
                    (client, ct) => client.DisconnectAsync(documentId, issuedBefore: changedAt, cancellationToken: ct));
        }
    }

    /// <summary>
    /// Unloads a document that is being deleted. Best effort: its rows go regardless, and the collab service can't
    /// write them back (the foreign keys refuse a state or projection without its document).
    /// </summary>
    public static async Task TryDeleteDocumentAsync(
        this ICollabClient collab, Guid documentId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await collab.DeleteDocumentAsync(documentId, cancellationToken);
        }
        catch (CollabRequestException ex) when (ex.Kind == CollabErrorKind.NotFound)
        {
            // Not loaded: nothing to unload.
        }
        catch (Exception ex) when (ex is CollabUnavailableException or CollabRequestException)
        {
            logger.LogWarning("Couldn't unload document {DocumentId} from the collab service: {Message}", documentId, ex.Message);
        }
    }
}
