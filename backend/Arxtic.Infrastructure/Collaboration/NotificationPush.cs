using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.LiveSections;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Runtime.Push;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Collaboration;

/// <summary>
/// Hands <see cref="UnseenNotifications.Kinds"/> to the shared packages' push, which sends them from the worker. A failure is
/// logged: the notifications page has them all.
/// </summary>
public sealed class NotificationPush(
    UsersDbContext db, IPush push, WorkspaceRefresh refresh, NotificationViews views, ILogger<NotificationPush> logger) : INotificationPush
{
    public async Task ShowAsync(IReadOnlyList<Notification> notifications, CancellationToken cancellationToken)
    {
        var urgent = notifications.Where(n => UnseenNotifications.Kinds.Contains(n.Kind)).ToLookup(n => n.UserId);
        if (urgent.Count == 0)
            return;
        try
        {
            var (ids, withDevice) = (urgent.Select(n => n.Key).ToList(), push.People);
            foreach (var person in await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && withDevice.Contains(u.Sub)).ToListAsync(cancellationToken))
            {
                // A device shows it without a sign-in, so also to someone who was removed since the last one.
                await refresh.RefreshAsync(person.Sub, cancellationToken);
                foreach (var item in await views.ReadAsync(person, urgent[person.Id], cancellationToken))
                    await push.PostAsync(person.Sub, item, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't show {Count} notifications on people's devices", notifications.Count);
        }
    }
}
