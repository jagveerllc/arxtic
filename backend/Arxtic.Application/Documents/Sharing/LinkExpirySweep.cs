using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Closes what expired links opened (CONTRACTS C16.7). An expired link already opens nothing (every read checks it),
/// so this only ends the connections its people still hold: for each unrevoked link whose <c>expires_at</c> has passed
/// and that hasn't been swept, the collab service closes the connections of the people holding its shares and refuses
/// their tokens issued before <c>expires_at</c>; then the link is marked swept. At most <see cref="BatchSize"/> links
/// per sweep. It also deletes the invitations that nobody accepted in time (C16.10).
/// </summary>
public sealed class LinkExpirySweep(
    IDocumentSharingRepository sharing,
    ShareRevocations revocations,
    TimeProvider time,
    ILogger<LinkExpirySweep> logger) : IScheduledSweep
{
    public const int BatchSize = 100;

    public string Name => "link expiry";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await sharing.DeleteExpiredInvitationsAsync(now, cancellationToken);
        var expired = await sharing.ListExpiredUnsweptLinksAsync(now, BatchSize, cancellationToken);
        foreach (var link in expired)
        {
            var holders = await sharing.ListUserIdsByLinkAsync(link.Id, cancellationToken);
            await revocations.DisconnectUsersAsync(link.DocumentId, holders, new DateTimeOffset(link.ExpiresAt!.Value, TimeSpan.Zero));
            link.MarkExpiryProcessed(now);
            await sharing.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Link {LinkId} of document {DocumentId} expired; closed the connections of {Count} people", link.Id, link.DocumentId, holders.Count);
        }
    }
}
