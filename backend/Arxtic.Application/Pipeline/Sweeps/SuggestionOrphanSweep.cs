using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Pipeline.Sweeps;

/// <summary>
/// Settles pending suggestions whose marks are gone from their documents (CONTRACTS C11): the
/// document's stored projection, written at least <see cref="Margin"/> after the suggestion, no longer lists it. A
/// direct-mode patch that went in (its run stopped before recording it) is Accepted and passed on; otherwise the
/// suggestion is Orphaned. The margin covers the collab service storing a projection a moment after it applied the
/// patch. One that another writer settles at the same moment is reloaded and checked again. A person's (or the
/// assistant's, or an agent's) that goes lets sections waiting for it run again (C20.5). It also records the blocks of
/// the assistant's and agents' suggestions the projection lists that hold none yet (a patch whose answer was lost, and
/// whose document couldn't be read then), so people can accept or reject them.
/// </summary>
public sealed class SuggestionOrphanSweep(
    ISuggestionRepository suggestions,
    SuggestionResolver resolver,
    SectionReviews reviews,
    IDocumentRepository documents,
    TimeProvider time,
    ILogger<SuggestionOrphanSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 200;
    public const int Tries = 3;
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);

    public string Name => "orphaned suggestions";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        await RecordUnsettledAsync(cancellationToken);
        var found = await suggestions.ListOrphanedAsync(Margin, BatchSize, cancellationToken);
        if (found.Count == 0)
            return;
        var now = time.GetUtcNow().UtcDateTime;
        var settled = 0;
        foreach (var suggestion in found)
        {
            try
            {
                for (var attempt = 1; attempt <= Tries && suggestion.IsPending; attempt++)
                {
                    try
                    {
                        await resolver.SettleWithoutMarksAsync(suggestion, now, cancellationToken);
                        settled++;
                        if (suggestion.AuthorKind != SuggestionAuthorKind.Section)
                            await reviews.SettledAsync(suggestion, await documents.GetProjectionAsync(suggestion.DocumentId, cancellationToken), cancellationToken);
                    }
                    catch (SuggestionResolvedException) when (attempt < Tries)
                    {
                        // Reloaded: someone resolved it meanwhile, or it is still pending and is tried again.
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't settle suggestion {SuggestionId} whose text is gone", suggestion.Id);
            }
        }
        if (settled > 0)
            logger.LogInformation("Settled {Count} suggestions whose text is gone from their documents", settled);
    }

    private async Task RecordUnsettledAsync(CancellationToken cancellationToken)
    {
        var found = await suggestions.ListUnsettledAsync(Margin, BatchSize, cancellationToken);
        var recorded = 0;
        foreach (var suggestion in found)
        {
            try
            {
                var projection = await documents.GetProjectionAsync(suggestion.DocumentId, cancellationToken);
                var blocks = projection?.Suggestions.FirstOrDefault(s => s.Id == suggestion.Id)?.Blocks ?? [];
                if (blocks.Count == 0 || !suggestion.IsPending || suggestion.Blocks.Count > 0)
                    continue;
                await resolver.RecordFromDocumentAsync(suggestion, blocks, time.GetUtcNow().UtcDateTime, cancellationToken);
                recorded++;
            }
            catch (SuggestionResolvedException)
            {
                // Settled by another writer meanwhile.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't record the blocks of suggestion {SuggestionId}", suggestion.Id);
            }
        }
        if (recorded > 0)
            logger.LogInformation("Recorded the blocks of {Count} suggestions whose patch had no answer", recorded);
    }
}
