using Arxtic.Application.Worker;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Embeds;

/// <summary>
/// Keeps <c>section_embeds</c> (CONTRACTS C42.4) and live values (C42.8) in step with the documents: it reads the projections the collab service
/// stored since its cursor (kept in <c>sweep_cursors</c>), and makes each host's rows match the projection's
/// <c>embeds</c>, remembering the section's document while the section is in the host's workspace. Only counts and lists
/// read the rows; the embed route reads the host's projection itself. The first sweep on an install starts at the
/// beginning, so documents that embedded sections before it are counted too. Up to <see cref="BatchesPerSweep"/>
/// batches of <see cref="BatchSize"/> per sweep, so it catches up after a pause.
/// </summary>
public sealed class EmbedSweep(
    ISectionEmbedRepository embeds,
    ILiveSectionRepository sections,
    LiveValues values,
    TimeProvider time,
    ILogger<EmbedSweep> logger) : IScheduledSweep
{
    public const string CursorName = "section-embeds";
    public const int BatchSize = 500;
    public const int BatchesPerSweep = 5;

    /// <summary>A projection is read once it is this old, so a store that commits late can't be passed over.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    public string Name => "section embeds";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var cursor = await embeds.GetCursorAsync(CursorName, cancellationToken) ?? new ProjectionCursor(DateTime.UnixEpoch, Guid.Empty);
        var hosts = 0;
        for (var i = 0; i < BatchesPerSweep; i++)
        {
            var batch = await embeds.ListUpdatedAsync(cursor, Settle, BatchSize, cancellationToken);
            if (batch.Count == 0)
                break;
            hosts += await BatchAsync(batch, cancellationToken);
            await values.RefreshAsync(batch.Select(p => p.DocumentId).ToList(), cancellationToken);
            cursor = new ProjectionCursor(batch[^1].UpdatedAt, batch[^1].DocumentId);
            await embeds.SetCursorAsync(CursorName, cursor, cancellationToken);
            if (batch.Count < BatchSize)
                break;
        }
        if (hosts > 0)
            logger.LogInformation("Brought the embeds of {Count} documents up to date", hosts);
    }

    private async Task<int> BatchAsync(IReadOnlyList<ProjectionEmbeds> batch, CancellationToken cancellationToken)
    {
        var ids = batch.SelectMany(p => p.Embeds).Select(e => e.SectionId).Distinct().ToList();
        var found = ids.Count == 0 ? [] : await sections.ListByIdsAsync(ids, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var hosts = 0;
        foreach (var projection in batch)
        {
            try
            {
                // A document that shows no embed and had none costs one indexed read.
                if (projection.Embeds.Count == 0 && (await embeds.ListByDocumentAsync(projection.DocumentId, cancellationToken)).Count == 0)
                    continue;
                var sources = found
                    .Where(s => s.WorkspaceId == projection.WorkspaceId && s.DocumentId != projection.DocumentId)
                    .ToDictionary(s => s.Id, s => s.DocumentId);
                await embeds.ReplaceAsync(projection.DocumentId, projection.WorkspaceId, projection.Embeds, sources, now, cancellationToken);
                hosts++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't record the embeds of document {DocumentId}", projection.DocumentId);
            }
        }
        return hosts;
    }
}
