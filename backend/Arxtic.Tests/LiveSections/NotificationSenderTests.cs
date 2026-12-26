using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.LiveSections;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The sender's de-duplication (CONTRACTS C23.1): one unread notification per person, kind and subject, also when
/// another event saves one at the same moment (the database's unique index refuses the second, and the sender looks
/// again).
/// </summary>
public sealed class NotificationSenderTests
{
    private static readonly Guid Workspace = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly Guid Cara = Guid.NewGuid();
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid ThreadId = Guid.NewGuid();

    private static NotificationDraft Reply(Guid userId, string title) =>
        new(Workspace, userId, NotificationKind.CommentReply, NotificationSubject.Thread(DocumentId, ThreadId), title, "A reply.");

    private static NotificationSender Sender(INotificationRepository repository) =>
        new(repository, new NoPush(), TimeProvider.System, NullLogger<NotificationSender>.Instance);

    [Fact]
    public async Task ANewEvent_RefreshesTheUnreadNotificationOfItsSubject()
    {
        var repository = new InMemoryNotificationRepository();
        var sender = Sender(repository);

        await sender.SendAsync([Reply(Bob, "First")], CancellationToken.None);
        await sender.SendAsync([Reply(Bob, "Second"), Reply(Cara, "Second")], CancellationToken.None);

        repository.Notifications.Should().HaveCount(2);
        repository.Notifications.Single(n => n.UserId == Bob).Title.Should().Be("Second");
    }

    [Fact]
    public async Task AnEventSavedAtTheSameMoment_IsRefreshed_NotAddedAgain()
    {
        var repository = new InMemoryNotificationRepository();
        var other = new Notification(Workspace, Bob, NotificationKind.CommentReply, NotificationSubject.Thread(DocumentId, ThreadId),
            "Saved elsewhere", "Another reply.", DateTime.UtcNow.AddSeconds(-1));
        repository.SavedConcurrently = other;
        var sender = Sender(repository);

        await sender.SendAsync([Reply(Bob, "Mine"), Reply(Cara, "Mine")], CancellationToken.None);

        repository.Duplicates.Should().Be(1);
        repository.Notifications.Should().HaveCount(2, "one for each person: Bob's is the other writer's, refreshed");
        repository.Notifications.Single(n => n.UserId == Bob).Should().BeSameAs(other);
        other.Title.Should().Be("Mine");
        other.ReadAt.Should().BeNull();
    }

    [Fact]
    public async Task ADuplicateEveryTime_GivesUpAfterItsAttempts()
    {
        var repository = new AlwaysDuplicate();
        var sender = Sender(repository);

        await FluentActions.Invoking(() => sender.SendAsync([Reply(Bob, "Mine")], CancellationToken.None))
            .Should().ThrowAsync<DuplicateNotificationException>();
        repository.Saves.Should().Be(DuplicateNotificationException.Attempts);
        await sender.TrySendAsync([Reply(Bob, "Mine")], CancellationToken.None);
    }

    private sealed class AlwaysDuplicate : INotificationRepository
    {
        private readonly InMemoryNotificationRepository _inner = new();

        public int Saves { get; private set; }

        public Task<ListPage<Notification>> ListAsync(
            Guid userId, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
            _inner.ListAsync(userId, filter, cursor, limit, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, DateTime>> ListUnreadPeopleAsync(
            IReadOnlyCollection<NotificationKind> kinds, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
            _inner.ListUnreadPeopleAsync(kinds, from, to, cancellationToken);

        public Task MarkReadAsync(Guid userId, IReadOnlyCollection<Guid>? ids, DateTime now, CancellationToken cancellationToken = default) =>
            _inner.MarkReadAsync(userId, ids, now, cancellationToken);

        public Task<Notification?> FindUnreadAsync(Guid userId, NotificationKind kind, NotificationSubject subject, CancellationToken cancellationToken = default) =>
            Task.FromResult<Notification?>(null);

        public Task AddAsync(Notification notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteByThreadAsync(Guid threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task MarkReadAsync(
            NotificationSubject subject, IReadOnlyCollection<NotificationKind> kinds, DateTime now, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Saves++;
            throw new DuplicateNotificationException();
        }
    }
}
