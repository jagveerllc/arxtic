using Arxtic.Application.Worker;
using Arxtic.Domain.Archives;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Archives;

/// <summary>
/// Deletes archives whose time is up (C48.5): a finished archive <c>Archives:RetentionHours</c> after it finished,
/// with its stored zip. One still queued or running is left to its job, unless it is <see cref="Abandoned"/> past its
/// expiry (its job is long gone: failed by the worker's recovery or never queued), when it is failed and deleted too.
/// At most <see cref="BatchSize"/> per sweep.
/// </summary>
public sealed class ArchiveExpirySweep(
    IArchiveRepository archives,
    ArchiveStore store,
    TimeProvider time,
    ILogger<ArchiveExpirySweep> logger) : IScheduledSweep
{
    public const int BatchSize = 50;

    /// <summary>How long past its expiry an unfinished archive is given before it counts as abandoned.</summary>
    public static readonly TimeSpan Abandoned = TimeSpan.FromHours(3);

    public string Name => "archive expiry";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var archive in await archives.ListExpiredAsync(now, BatchSize, cancellationToken))
        {
            if (!archive.IsFinished && archive.ExpiresAt > now - Abandoned)
                continue;
            await store.DeleteAsync(archive, cancellationToken);
            archives.Remove(archive);
            await archives.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Deleted {Status} archive {ArchiveId} of workspace {WorkspaceId}: expired", archive.Status, archive.Id, archive.WorkspaceId);
        }
    }
}
