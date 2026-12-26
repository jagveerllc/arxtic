using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents;

public static class ProjectionLog
{
    /// <summary>
    /// Logs, at Warning with the document's ID, the entries <see cref="Projection.FromJson"/> left out for an ID that
    /// isn't a UUID. Returns the projection.
    /// </summary>
    public static Projection LogSkipped(this Projection projection, ILogger logger, Guid documentId)
    {
        if (projection.Skipped.Count > 0)
            logger.LogWarning(
                "The projection of document {DocumentId} has {Count} entries whose ID isn't a UUID; they were skipped: {Skipped}",
                documentId, projection.Skipped.Count, string.Join("; ", projection.Skipped));
        return projection;
    }
}
