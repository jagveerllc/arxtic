using Arxtic.Application.Collaboration;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// People's suggestions (CONTRACTS C20.4). What a person types in suggesting mode is marked with their suggestion's ID
/// in the document, and the collab service keeps only marks it sanctioned (C20.3), so the document is the record: a
/// person's suggestion's blocks are the projection's <c>suggestions[].blocks</c> for its ID, followed whenever it is
/// listed, before every resolve, and by <c>PersonSuggestionSweep</c>. Its notifications:
/// <list type="bullet">
/// <item><c>ChangesWaiting</c> (no section) to <see cref="ResponsiblePeople"/>, unless they wrote it: when it holds blocks
/// it didn't before; refreshed per suggestion, and read for everyone once it is settled.</item>
/// <item><c>SuggestionResolved</c> to its author when someone else settles it (View level or more).</item>
/// </list>
/// </summary>
public sealed class PersonSuggestions(
    ISuggestionRepository suggestions,
    IDocumentAccessResolver resolver,
    IUserRepository users,
    ResponsiblePeople responsible,
    NotificationSender sender,
    ILogger<PersonSuggestions> logger)
{
    /// <summary>
    /// Brings the pending people's suggestions among <paramref name="list"/> in line with <paramref name="projection"/>
    /// and saves them. With <paramref name="notify"/>, the document's people hear about those holding new blocks.
    /// Another writer saving one first (an accept) leaves it as that writer saved it.
    /// </summary>
    public async Task FollowAsync(
        Document document, IReadOnlyList<Suggestion> list, Projection projection, bool notify, CancellationToken cancellationToken)
    {
        var people = list.Where(s => s.IsPending && s.AuthorKind == SuggestionAuthorKind.Person).ToList();
        if (people.Count == 0)
            return;
        var grown = people.Where(s => s.FollowDocument(PendingBlocks(projection, s.Id)).Count > 0).ToList();
        try
        {
            await suggestions.SaveChangesAsync(cancellationToken);
        }
        catch (ConflictException)
        {
            // Reloaded: someone resolved one meanwhile. The next read follows the document again.
            logger.LogDebug("People's suggestions on document {DocumentId} changed while they were followed", document.Id);
            return;
        }
        if (notify)
            foreach (var suggestion in grown.Where(s => s.IsPending))
                await ChangesWaitingAsync(document, suggestion, cancellationToken);
    }

    /// <summary>
    /// The blocks the projection lists for a suggestion, each with its op: <c>insert</c> when the block is only a pending
    /// insertion (it isn't in the accepted view's <c>blocks</c>), otherwise <c>replace</c>. The projection doesn't say
    /// whether a block that is there is wholly marked for deletion, so such a block reads as <c>replace</c> too.
    /// </summary>
    public static IReadOnlyList<(string Block, string Op)> PendingBlocks(Projection projection, Guid suggestionId)
    {
        var listed = projection.Suggestions.FirstOrDefault(s => s.Id == suggestionId)?.Blocks ?? [];
        if (listed.Count == 0)
            return [];
        var accepted = projection.Blocks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        return listed.Select(b => (b, accepted.Contains(b) ? "replace" : "insert")).ToList();
    }

    /// <summary>
    /// <c>ChangesWaiting</c> for a suggestion outside live sections that isn't a section run's (a person's, or an agent's;
    /// the assistant's aren't notified): to the people responsible for the document, unless they wrote it themselves. An
    /// agent's is told to its token's person too when they are one of them, since the agent works on its own.
    /// </summary>
    public async Task ChangesWaitingAsync(Document document, Suggestion suggestion, CancellationToken cancellationToken)
    {
        var people = (await responsible.OfAsync(document, [], cancellationToken))
            .Where(p => p != suggestion.AuthorUserId || suggestion.AuthorKind == SuggestionAuthorKind.Agent);
        // A person's summary is a sentence already: "Ada suggested changes to 2 blocks". An agent wrote its own.
        var (text, detail) = suggestion.AuthorKind == SuggestionAuthorKind.Person && suggestion.Summary.Length > 0 ? (suggestion.Summary, "")
            : ($"{suggestion.AuthorName} suggested changes", suggestion.Summary);
        await sender.TrySendAsync(people.Select(to => new NotificationDraft(document.WorkspaceId, to, NotificationKind.ChangesWaiting,
            NotificationSubject.Suggestion(document.Id, suggestion.Id), text, detail,
            ActorUserId: suggestion.AuthorUserId)).ToList(), cancellationToken);
    }

    /// <summary>
    /// Nobody needs to look at a suggestion that no longer waits, nor at a request to review a document where none does.
    /// </summary>
    public async Task SettleAsync(Suggestion suggestion, CancellationToken cancellationToken)
    {
        if (suggestion.IsPending)
            return;
        await sender.TrySettleAsync(NotificationSubject.Suggestion(suggestion.DocumentId, suggestion.Id), [NotificationKind.ChangesWaiting], cancellationToken);
        if ((await suggestions.ListByDocumentAsync(suggestion.DocumentId, SuggestionStatus.Pending, cancellationToken)).Count == 0)
            await sender.TrySettleAsync(NotificationSubject.Document(suggestion.DocumentId), [NotificationKind.ReviewRequested], cancellationToken);
    }

    /// <summary>
    /// <c>SuggestionResolved</c> to a person's suggestion's author once someone else (<paramref name="byUserId"/>) has
    /// accepted, rejected or partly accepted it.
    /// </summary>
    public async Task ResolvedAsync(Document document, Suggestion suggestion, Guid byUserId, CancellationToken cancellationToken)
    {
        if (suggestion.IsPending || suggestion.AuthorKind != SuggestionAuthorKind.Person || suggestion.AuthorUserId is not { } author
            || author == byUserId)
            return;
        var outcome = suggestion.Status switch
        {
            SuggestionStatus.Accepted => "accepted",
            SuggestionStatus.Rejected => "rejected",
            SuggestionStatus.PartiallyAccepted => "partly accepted",
            _ => null
        };
        if (outcome is null)
            return;
        var readers = await CollaborationAccess.ReadersAsync(resolver, users, [author], document.Id, DocumentAccessLevel.View, cancellationToken);
        if (!readers.ContainsKey(author))
            return;
        var by = await users.GetByIdAsync(byUserId, cancellationToken) is { } user ? UserRef.From(user).Name : "Someone";
        await sender.TrySendAsync([new NotificationDraft(document.WorkspaceId, author, NotificationKind.SuggestionResolved,
            NotificationSubject.Suggestion(document.Id, suggestion.Id), $"{by} {outcome} your suggestion", "", ActorUserId: byUserId)],
            cancellationToken);
    }

    /// <summary>The outcome was taken back: its author needn't look at it any more.</summary>
    public Task ReopenedAsync(Suggestion suggestion, CancellationToken cancellationToken) =>
        suggestion.AuthorKind != SuggestionAuthorKind.Person ? Task.CompletedTask
            : sender.TrySettleAsync(NotificationSubject.Suggestion(suggestion.DocumentId, suggestion.Id), [NotificationKind.SuggestionResolved], cancellationToken);
}
