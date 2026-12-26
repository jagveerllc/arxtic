using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.Sources;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.LiveSections;

/// <summary>
/// Inbox notifications about live sections (CONTRACTS C11): a suggestion waiting, a Watch section gone stale, a run
/// that failed for good, a source that can't be read any more. They go to <see cref="ResponsiblePeople"/>. A section has
/// at most one unread notification of each kind per person; a newer event refreshes it, and with it who caused it: the
/// person whose agent suggested, or nobody for the section's own run, so the actor always goes with the text (account
/// erasure deletes the notifications a person caused). Once what one asked for is done, by anyone, it is read for
/// everyone (<see cref="SettleAsync"/>). The project's channel gets each of a section's events too, and an update that
/// went in directly, which isn't in anyone's inbox (C47).
/// </summary>
public sealed class SectionNotifier(
    NotificationSender sender,
    ResponsiblePeople responsible,
    ILiveSectionRepository sections,
    IDocumentRepository documents,
    ProjectPosts posts) : ISourceReadabilityListener
{
    public Task ChangesWaitingAsync(
        LiveSection section, Document document, string summary, CancellationToken cancellationToken, Guid? suggestionId = null) =>
        TellAsync(section, document, NotificationKind.ChangesWaiting, SectionEvents.ChangesWaiting,
            $"Changes waiting for review in {section.Title}", summary, cancellationToken, suggestionId: suggestionId);

    /// <summary>
    /// An agent's suggestion in the section waits too: the same notification, naming whose it is, caused by the agent's
    /// person (its <see cref="Suggestion.AuthorUserId"/>), who is still told when the section or the document is theirs.
    /// </summary>
    public Task ChangesWaitingAsync(LiveSection section, Document document, Suggestion suggestion, CancellationToken cancellationToken) =>
        TellAsync(section, document, NotificationKind.ChangesWaiting, SectionEvents.ChangesWaiting,
            $"{suggestion.AuthorName} suggested changes to {section.Title}", suggestion.Summary, cancellationToken, suggestion.AuthorUserId, suggestion.Id);

    /// <summary>A run's update went in directly: only the project's channel hears of it.</summary>
    public Task UpdatedAsync(LiveSection section, Document document, string summary, CancellationToken cancellationToken) =>
        PostAsync(SectionEvents.Updated, $"{section.Title} was updated", summary, section, document, suggestionId: null, cancellationToken);

    public Task StaleAsync(LiveSection section, Document document, string reason, CancellationToken cancellationToken) =>
        TellAsync(section, document, NotificationKind.SectionStale, SectionEvents.Stale, $"Inputs changed for {section.Title}", reason, cancellationToken);

    public Task FailingAsync(LiveSection section, Document document, string error, CancellationToken cancellationToken) =>
        TellAsync(section, document, NotificationKind.SectionFailing, SectionEvents.Failing, $"Update failed for {section.Title}", error, cancellationToken);

    /// <summary>
    /// The section's notifications that no longer hold (nothing waits, it isn't stale, it doesn't fail) are read for
    /// everyone. Call it once whatever changed the section is saved.
    /// </summary>
    public Task SettleAsync(LiveSection section, CancellationToken cancellationToken)
    {
        var done = new List<NotificationKind>();
        if (section.PendingSuggestions == 0)
            done.Add(NotificationKind.ChangesWaiting);
        if (section.StaleReason is null)
            done.Add(NotificationKind.SectionStale);
        if (section.LastError is null)
            done.Add(NotificationKind.SectionFailing);
        return sender.TrySettleAsync(NotificationSubject.Section(section.DocumentId, section.Id), done, cancellationToken);
    }

    /// <summary>
    /// A source stopped being readable, or can be read again. The people of each document that reads it are told once,
    /// about all its sections together; once it reads again, that notification is read.
    /// </summary>
    public async Task ReadabilityChangedAsync(Source source, CancellationToken cancellationToken)
    {
        foreach (var readers in (await sections.ListReadingSourceAsync(source.Id, cancellationToken)).Where(s => s.IsActive).GroupBy(s => s.DocumentId))
        {
            if (!source.IsUnreadable)
            {
                await sender.TrySettleAsync(NotificationSubject.Document(readers.Key), [NotificationKind.SourceUnreadable], cancellationToken);
                continue;
            }
            if (await documents.GetByIdAsync(readers.Key, cancellationToken) is not { IsTrashed: false } document)
                continue;
            var titles = string.Join(", ", readers.Select(s => $"\"{s.Title}\""));
            var people = await responsible.OfAsync(document, readers.Select(s => s.CreatedByUserId), cancellationToken);
            await sender.TrySendAsync(people.Select(userId => new NotificationDraft(document.WorkspaceId, userId,
                NotificationKind.SourceUnreadable, NotificationSubject.Document(document.Id), $"{source.Name} can't be read",
                $"{titles} can't be checked. {source.LastError}")).ToList(), cancellationToken);
        }
    }

    /// <summary>The same words in the inboxes and in the project's channel.</summary>
    /// <param name="actorUserId">Who caused it (the person whose agent suggested), or null for the section's own run.</param>
    private async Task TellAsync(
        LiveSection section, Document document, NotificationKind kind, string sectionEvent, string text, string detail,
        CancellationToken cancellationToken, Guid? actorUserId = null, Guid? suggestionId = null)
    {
        var people = await responsible.OfAsync(document, [section.CreatedByUserId], cancellationToken);
        await sender.SendAsync(people.Select(userId => new NotificationDraft(section.WorkspaceId, userId, kind,
            NotificationSubject.Section(document.Id, section.Id), text, detail, ActorUserId: actorUserId)).ToList(), cancellationToken);
        await PostAsync(sectionEvent, text, detail, section, document, suggestionId, cancellationToken);
    }

    private Task PostAsync(
        string sectionEvent, string text, string detail, LiveSection section, Document document, Guid? suggestionId,
        CancellationToken cancellationToken) =>
        posts.PostAsync(document, sectionEvent, text, detail,
            sectionEvent != SectionEvents.ChangesWaiting ? $"section={section.Id}"
                : suggestionId is null ? "panel=changes" : $"panel=changes&suggestion={suggestionId}",
            new PostedItem(SectionId: section.Id, SuggestionId: suggestionId), cancellationToken);
}
