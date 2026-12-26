using Arxtic.Application.Authorization;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Jagveer.Platform.Accounts.Client;
using Jagveer.Platform.Contracts.Notifications;
using Jagveer.Platform.Runtime.Email;

namespace Arxtic.Application.LiveSections.Notifications;

/// <summary>
/// The notifications worth an email to someone who isn't here, or showing on their phone (CONTRACTS C23.3, C23.4): what
/// somebody did that concerns them, and what stands still until they act. Changes that wait and inputs that changed come
/// with every update of a source, so they are in the summary instead (<see cref="DigestWriter"/>), and a weekly report has
/// its own email.
/// </summary>
public sealed class UnseenNotifications(INotificationRepository notifications, IUserRepository users, NotificationViews views) : IUnseenNotifications
{
    public static readonly IReadOnlyList<NotificationKind> Kinds =
        [.. Enum.GetValues<NotificationKind>().Except([NotificationKind.ChangesWaiting, NotificationKind.SectionStale, NotificationKind.WeeklyReport])];

    public async Task<IReadOnlyList<NotificationReader>> PeopleAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var latest = await notifications.ListUnreadPeopleAsync(Kinds, from.UtcDateTime, to.UtcDateTime, ct);
        return (await users.GetByIdsAsync(latest.Keys, ct))
            .Select(u => new NotificationReader(u.Sub, latest[u.Id], u.NotificationsSeenAt, u.NotificationsMailedAt)).ToList();
    }

    public async Task<IReadOnlyList<NotificationItem>> ReadAsync(string sub, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var filter = new NotificationFilter(Unread: true, Kinds, Since: from.UtcDateTime, Until: to.UtcDateTime);
        return (await views.ReadAsync(await users.RequireAsync(sub, ct), filter, cursor: null, EmailClient.MaxItems, ct)).Items;
    }

    public async Task SetMailedAsync(string sub, DateTimeOffset to, CancellationToken ct) =>
        await users.SetNotificationsMailedAsync((await users.RequireAsync(sub, ct)).Id, to.UtcDateTime, ct);
}
