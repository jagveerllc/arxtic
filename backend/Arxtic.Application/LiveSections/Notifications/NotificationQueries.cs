using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using FluentValidation;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Notifications;
using MediatR;

namespace Arxtic.Application.LiveSections.Notifications;

/// <summary>An entry of the notifications page (CONTRACTS C23.1), with what a program needs beside it.</summary>
public sealed record NotificationView(Guid Id, string Text, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt)
    : NotificationItem(Id, Text, CreatedAt, ReadAt)
{
    public required NotificationKind Kind { get; init; }
    public required Guid DocumentId { get; init; }
}

/// <summary>
/// Who may see a notification, by their level on its document now (CONTRACTS C23.1): the live section kinds and
/// changes waiting need Edit (their bodies show pending changes), and so do a review reminder and a request to review;
/// comment kinds need Comment; a share invitation, a mention in the body and a resolved suggestion need View. A
/// notification its reader can't see is neither listed nor counted.
/// </summary>
public static class NotificationVisibility
{
    public static DocumentAccessLevel Needed(Notification notification) => notification.Kind switch
    {
        NotificationKind.ChangesWaiting or NotificationKind.SectionStale or NotificationKind.SectionFailing or NotificationKind.SourceUnreadable
            or NotificationKind.ReviewDue or NotificationKind.ReviewRequested => DocumentAccessLevel.Edit,
        NotificationKind.Mention when notification.ThreadId is null => DocumentAccessLevel.View,
        NotificationKind.Mention or NotificationKind.CommentReply or NotificationKind.CommentAdded or NotificationKind.CommentAssigned
            => DocumentAccessLevel.Comment,
        _ => DocumentAccessLevel.View
    };

    /// <summary>
    /// The SPA route for <paramref name="reader"/>: comment kinds open the thread, suggestion kinds the suggestion, a
    /// review reminder the document's review, a request to review its changes, a weekly report the latest one.
    /// </summary>
    public static string Url(Notification notification, DocumentCaller reader)
    {
        var document = DocumentUrl(notification.DocumentId, reader);
        return notification switch
        {
            { Kind: NotificationKind.ReviewDue } => $"{document}?review=open",
            { Kind: NotificationKind.ReviewRequested } => $"{document}?panel=changes",
            { Kind: NotificationKind.WeeklyReport } => $"{document}?panel=history&version=report",
            { ThreadId: { } thread } => $"{document}?panel=comments&thread={thread}",
            { SuggestionId: { } suggestion } => $"{document}?panel=changes&suggestion={suggestion}",
            { SectionId: { } section } => $"{document}?section={section}",
            _ => document
        };
    }

    /// <summary>The SPA route of a document for <paramref name="reader"/>: under its workspace for members, under <c>/shared</c> for guests.</summary>
    public static string DocumentUrl(Guid documentId, DocumentCaller reader) =>
        reader.IsGuest ? $"/shared/d/{documentId}" : $"/w/{reader.Workspace.Slug}/d/{documentId}";
}

/// <summary>A person's notifications, without those they may not see now.</summary>
public sealed class VisibleNotifications(IDocumentAccessResolver resolver, INotificationRepository notifications)
{
    /// <summary>
    /// A page, each with the reader's access to its document. Some may be hidden, so there can be fewer than
    /// <paramref name="limit"/>, but never none while the list goes on.
    /// </summary>
    public async Task<ListPage<(Notification Notification, DocumentCaller Reader)>> ReadAsync(
        User reader, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        var access = new Dictionary<Guid, DocumentCaller?>();
        while (true)
        {
            var page = await notifications.ListAsync(reader.Id, filter, cursor, limit, cancellationToken);
            var visible = await OfAsync(reader, page.Items, access, cancellationToken);
            if (visible.Count > 0 || page.NextCursor is null)
                return page.With(visible);
            cursor = page.NextCursor;
        }
    }

    /// <summary>Those of <paramref name="batch"/> that their reader may see.</summary>
    public async Task<IReadOnlyList<(Notification Notification, DocumentCaller Reader)>> OfAsync(
        User reader, IEnumerable<Notification> batch, Dictionary<Guid, DocumentCaller?> access, CancellationToken cancellationToken)
    {
        var visible = new List<(Notification, DocumentCaller)>();
        foreach (var notification in batch)
        {
            if (!access.TryGetValue(notification.DocumentId, out var caller))
                access[notification.DocumentId] = caller = await resolver.ResolveAsync(reader.Sub, notification.DocumentId, cancellationToken);
            if (caller is not null && caller.Level >= NotificationVisibility.Needed(notification))
                visible.Add((notification, caller));
        }
        return visible;
    }
}

/// <summary>
/// A page of the caller's notifications across their workspaces and the documents shared with them (CONTRACTS C23.2),
/// newest first: all, only unread ones, or only some <see cref="Kinds"/>.
/// </summary>
public sealed record ListNotificationsQuery(
    string Sub, string? Cursor = null, int? Limit = null, bool Unread = false, IReadOnlyList<string>? Kinds = null)
    : IRequest<ListPage<NotificationView>>;

public sealed class ListNotificationsQueryValidator : AbstractValidator<ListNotificationsQuery>
{
    public ListNotificationsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleForEach(x => x.Kinds).IsEnumName(typeof(NotificationKind)).WithMessage("'{PropertyValue}' isn't a kind of notification.");
    }
}

public sealed class ListNotificationsQueryHandler(IUserRepository users, NotificationViews views)
    : IRequestHandler<ListNotificationsQuery, ListPage<NotificationView>>
{
    public async Task<ListPage<NotificationView>> Handle(ListNotificationsQuery request, CancellationToken cancellationToken) =>
        await views.ReadAsync(
            await users.RequireAsync(request.Sub, cancellationToken),
            new NotificationFilter(request.Unread, request.Kinds?.Select(Enum.Parse<NotificationKind>).ToList()),
            request.Cursor, request.Limit, cancellationToken);
}

/// <summary>A person's <see cref="VisibleNotifications"/> as the page, the emails and their devices say them.</summary>
public sealed class NotificationViews(IUserRepository users, VisibleNotifications notifications)
{
    public async Task<ListPage<NotificationView>> ReadAsync(
        User reader, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        var page = await notifications.ReadAsync(reader, filter, cursor, limit, cancellationToken);
        return page.With(await SayAsync(page.Items, cancellationToken));
    }

    /// <summary>Some of the reader's notifications, without those they may not see.</summary>
    public async Task<IReadOnlyList<NotificationView>> ReadAsync(User reader, IEnumerable<Notification> some, CancellationToken cancellationToken) =>
        await SayAsync(await notifications.OfAsync(reader, some, [], cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<NotificationView>> SayAsync(
        IReadOnlyList<(Notification Notification, DocumentCaller Reader)> visible, CancellationToken cancellationToken)
    {
        var actorIds = visible.Select(x => x.Notification.ActorUserId).OfType<Guid>().Distinct().ToList();
        var actors = (await users.GetByIdsAsync(actorIds, cancellationToken)).ToDictionary(u => u.Id, u => u.DisplayName);
        return visible.Select(x => View(x.Notification, x.Reader, x.Notification.ActorUserId is { } actor ? actors.GetValueOrDefault(actor) : null)).ToList();
    }

    private static NotificationView View(Notification notification, DocumentCaller reader, string? by) =>
        new(notification.Id, notification.Title, notification.CreatedAt, notification.ReadAt)
        {
            Kind = notification.Kind,
            DocumentId = notification.DocumentId,
            By = by,
            Quote = notification.Body.Length == 0 ? null : notification.Body,
            // The document too, unless the sentence names it.
            Place = notification.Title.Contains(reader.Document.Title, StringComparison.Ordinal) ? reader.Workspace.Name
                : $"{reader.Document.Title} · {reader.Workspace.Name}",
            Url = NotificationVisibility.Url(notification, reader)
        };
}

/// <summary>How many of the caller's notifications are unread and came after they last had the list in front of them, up to <see cref="Cap"/>.</summary>
public sealed record CountNewNotificationsQuery(string Sub) : IRequest<int>
{
    /// <summary>The sidebar shows 99+ beyond 99.</summary>
    public const int Cap = 100;
}

public sealed class CountNewNotificationsQueryHandler(IUserRepository users, VisibleNotifications notifications)
    : IRequestHandler<CountNewNotificationsQuery, int>
{
    public async Task<int> Handle(CountNewNotificationsQuery request, CancellationToken cancellationToken)
    {
        var user = await users.RequireAsync(request.Sub, cancellationToken);
        var filter = new NotificationFilter(Unread: true, Since: user.NotificationsSeenAt);
        return (await notifications.ReadAsync(user, filter, cursor: null, CountNewNotificationsQuery.Cap, cancellationToken)).Items.Count;
    }
}

/// <summary>The caller has the list in front of them: nothing in it is new any more.</summary>
public sealed record SeeNotificationsCommand(string Sub) : IRequest;

public sealed class SeeNotificationsCommandHandler(IUserRepository users, TimeProvider time) : IRequestHandler<SeeNotificationsCommand>
{
    public async Task Handle(SeeNotificationsCommand request, CancellationToken cancellationToken) =>
        await users.SeeNotificationsAsync(
            (await users.RequireAsync(request.Sub, cancellationToken)).Id, time.GetUtcNow().UtcDateTime, cancellationToken);
}

/// <summary>Marks the caller's notifications read: those with these <see cref="Ids"/>, or without ids all of them.</summary>
public sealed record MarkNotificationsReadCommand(string Sub, IReadOnlyList<Guid>? Ids) : IRequest;

public sealed class MarkNotificationsReadCommandValidator : AbstractValidator<MarkNotificationsReadCommand>
{
    public MarkNotificationsReadCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.Ids).Must(ids => ids is null || ids.Count <= 500).WithMessage("At most 500 ids at once.");
    }
}

public sealed class MarkNotificationsReadCommandHandler(IUserRepository users, INotificationRepository notifications, TimeProvider time)
    : IRequestHandler<MarkNotificationsReadCommand>
{
    public async Task Handle(MarkNotificationsReadCommand request, CancellationToken cancellationToken) =>
        await notifications.MarkReadAsync(
            (await users.RequireAsync(request.Sub, cancellationToken)).Id, request.Ids, time.GetUtcNow().UtcDateTime, cancellationToken);
}
