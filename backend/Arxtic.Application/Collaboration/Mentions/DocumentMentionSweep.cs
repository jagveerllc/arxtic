using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.Worker;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Collaboration.Mentions;

/// <summary>
/// Mentions in documents' bodies (CONTRACTS C19.6), found by reading the projections the collab service stored since
/// the sweep's cursor (kept in <c>sweep_cursors</c>), so collab never calls the API. Each person a document mentions is
/// recorded once (<c>document_mentions</c>) and told once, as mentioned by whoever last edited it, when their level on
/// it is View or more: a person without access then is told when a later edit finds them with access. Nobody is told
/// about a mention they wrote, or in a document in the trash. The first sweep on an install starts at the newest
/// projection, so mentions that were there before it are never announced.
/// </summary>
public sealed class DocumentMentionSweep(
    IDocumentMentionRepository mentions,
    IDocumentRepository documents,
    IDocumentAccessResolver resolver,
    IUserRepository users,
    NotificationSender sender,
    TimeProvider time,
    ILogger<DocumentMentionSweep> logger) : IScheduledSweep
{
    public const string CursorName = "document-mentions";
    public const int BatchSize = 500;

    /// <summary>A projection is read once it is this old, so a store that commits late can't be passed over.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    public string Name => "document mentions";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var cursor = await mentions.GetCursorAsync(CursorName, cancellationToken);
        if (cursor is null)
        {
            await mentions.SetCursorAsync(CursorName, await mentions.NewestAsync(cancellationToken) ?? new ProjectionCursor(DateTime.UnixEpoch, Guid.Empty),
                cancellationToken);
            return;
        }

        var batch = await mentions.ListUpdatedAsync(cursor, Settle, BatchSize, cancellationToken);
        var told = 0;
        foreach (var projection in batch)
        {
            try
            {
                told += await DocumentAsync(projection, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't read the mentions of document {DocumentId}", projection.DocumentId);
            }
        }
        if (batch.Count > 0)
            await mentions.SetCursorAsync(CursorName, new ProjectionCursor(batch[^1].UpdatedAt, batch[^1].DocumentId), cancellationToken);
        if (told > 0)
            logger.LogInformation("Told {Count} people they were mentioned in documents", told);
    }

    private async Task<int> DocumentAsync(ProjectionMentions projection, CancellationToken cancellationToken)
    {
        if (projection.UserIds.Count == 0 || await documents.GetByIdAsync(projection.DocumentId, cancellationToken) is not { IsTrashed: false } document)
            return 0;
        var now = time.GetUtcNow().UtcDateTime;
        var waiting = new List<Guid>();
        foreach (var userId in projection.UserIds.Distinct())
        {
            if (await mentions.TryAddAsync(new DocumentMention(document.Id, userId, now), cancellationToken)
                || await mentions.GetAsync(document.Id, userId, cancellationToken) is { NotifiedAt: null })
                waiting.Add(userId);
        }
        if (waiting.Count == 0)
            return 0;

        var actor = document.LastEditedByUserId is { } editor ? await users.GetByIdAsync(editor, cancellationToken) : null;
        var readers = await CollaborationAccess.ReadersAsync(resolver, users, waiting, document.Id, DocumentAccessLevel.View, cancellationToken);
        var drafts = new List<NotificationDraft>();
        foreach (var userId in waiting)
        {
            var self = userId == actor?.Id;
            // Without access now, they're told when a later edit finds them with access.
            if (!self && !readers.ContainsKey(userId))
                continue;
            // Another sweep told them first; or they wrote the mention themselves, which is settled as told.
            if (!await mentions.TryMarkNotifiedAsync(document.Id, userId, now, cancellationToken) || self)
                continue;
            drafts.Add(new NotificationDraft(document.WorkspaceId, userId, NotificationKind.Mention, NotificationSubject.Document(document.Id),
                actor is null ? $"You were mentioned in {document.Title}" : $"{UserRef.From(actor).Name} mentioned you in {document.Title}",
                "", ActorUserId: actor?.Id));
        }
        await sender.TrySendAsync(drafts, cancellationToken);
        return drafts.Count;
    }
}
