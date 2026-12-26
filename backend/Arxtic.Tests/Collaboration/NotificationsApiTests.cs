using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using FluentAssertions;
using Jagveer.Platform.Runtime.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Notifications from comments and the inbox (CONTRACTS C19.7, C23.1, C23.2): who is told about a new thread or a
/// reply, one unread notification per person, thread and kind, visibility by the reader's level now, the inbox across
/// workspaces and shared documents with each one's URL, its pages and filters, what counts as new, and marking read.
/// </summary>
public sealed class NotificationsApiTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<JsonElement> PageAsync(User who, string query = "") => _h.As(who).GetFromJsonAsync<JsonElement>($"/api/notifications{query}");

    private async Task<List<JsonElement>> InboxAsync(User who, string query = "") =>
        [.. (await PageAsync(who, query)).GetProperty("items").EnumerateArray()];

    private async Task<int> CountAsync(User who) =>
        (await _h.As(who).GetFromJsonAsync<JsonElement>("/api/notifications/count")).GetProperty("count").GetInt32();

    private Notification Add(User who, Guid document, NotificationKind kind, int minutesAgo, string title = "Update failed for Pricing", string body = "")
    {
        var notification = new Notification(_h.Acme.Id, who.Id, kind, NotificationSubject.Document(document), title, body, DateTime.UtcNow.AddMinutes(-minutesAgo));
        _h.Notifications.Notifications.Add(notification);
        return notification;
    }

    [Fact]
    public async Task ANewThread_TellsTheDocumentsCreator_UnlessTheyStartedIt()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);

        await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "A question" });
        await _h.StartThreadAsync(_h.Owner, doc, new { body = "My own note" });

        var told = _h.Notifications.Notifications.Should().ContainSingle().Subject;
        (told.UserId, told.Kind, told.ActorUserId).Should().Be((_h.Owner.Id, NotificationKind.CommentAdded, _h.GuestCommenter.Id));
        told.Title.Should().Be("Gwen commented on Competitor brief");
        told.Body.Should().Be("A question");
    }

    [Fact]
    public async Task AReply_TellsTheThreadsAuthorAndEveryoneWhoReplied_ButNotItsOwnAuthor_AndAMentionOnce()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var thread = (await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Start" })).GetProperty("id").GetGuid();
        await _h.ReplyAsync(_h.Member, thread, "First reply");
        await _h.ReplyAsync(_h.Admin, thread, "Second reply");
        _h.Notifications.Notifications.Clear();

        await _h.ReplyAsync(_h.Member, thread, $"Third, {CollaborationApiHarness.Mention(_h.Admin)}");

        var told = _h.Notifications.Notifications.Select(n => (n.UserId, n.Kind)).ToList();
        told.Should().BeEquivalentTo(new[]
        {
            (_h.GuestCommenter.Id, NotificationKind.CommentReply),
            (_h.Admin.Id, NotificationKind.Mention)
        }, "Max wrote it, and Ada is told once, as mentioned; Olivia created the document but never wrote in the thread");
    }

    [Fact]
    public async Task OneUnreadNotificationPerThread_IsRefreshedByANewerReply_AndAReadOneMakesANewOne()
    {
        var doc = await _h.DocumentAsync();
        var thread = (await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Start" })).GetProperty("id").GetGuid();
        _h.Notifications.Notifications.Clear();

        await _h.ReplyAsync(_h.Member, thread, "One");
        await _h.ReplyAsync(_h.Owner, thread, "Two");

        var unread = _h.Notifications.Notifications.Where(n => n.UserId == _h.GuestCommenter.Id).ToList();
        unread.Should().ContainSingle();
        unread[0].Body.Should().Be("Two");
        unread[0].ActorUserId.Should().Be(_h.Owner.Id);

        unread[0].MarkRead(DateTime.UtcNow);
        await _h.ReplyAsync(_h.Member, thread, "Three");
        _h.Notifications.Notifications.Count(n => n.UserId == _h.GuestCommenter.Id).Should().Be(2);
    }

    [Fact]
    public async Task PeopleWhoCanOnlyView_AreNotToldAboutComments_AndLosingCommentHidesThem()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var thread = (await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Start" })).GetProperty("id").GetGuid();
        // Gwen's share is lowered to View: her reply notification is hidden from her, but stays.
        await _h.ReplyAsync(_h.Member, thread, "Reply");
        _h.Grants.Grant(_h.GuestCommenter, doc, DocumentAccessLevel.View);

        (await InboxAsync(_h.GuestCommenter)).Should().BeEmpty("a comment kind needs Comment now");
        (await CountAsync(_h.GuestCommenter)).Should().Be(0);
        _h.Notifications.Notifications.Should().Contain(n => n.UserId == _h.GuestCommenter.Id);

        _h.Grants.Grant(_h.GuestCommenter, doc, DocumentAccessLevel.Comment);
        (await InboxAsync(_h.GuestCommenter)).Should().ContainSingle();
        (await CountAsync(_h.GuestCommenter)).Should().Be(1);
    }

    [Fact]
    public async Task TheInbox_SpansWorkspacesAndSharedDocuments_WithEachOnesUrl()
    {
        var acmeDoc = await _h.DocumentAsync();
        var otherDoc = await _h.Live.CreateDocumentAsync("Theirs", _h.Outsider, _h.Live.Elsewhere);
        _h.Grants.Grant(_h.Member, otherDoc, DocumentAccessLevel.Comment);
        var acmeThread = (await _h.StartThreadAsync(_h.Owner, acmeDoc, new { body = $"{CollaborationApiHarness.Mention(_h.Member)} here" }))
            .GetProperty("id").GetGuid();
        var otherThread = await _h.As(_h.Outsider).PostAsJsonAsync(_h.Url($"documents/{otherDoc}/comments", _h.Other),
            new { body = $"{CollaborationApiHarness.Mention(_h.Member)} there" });
        otherThread.StatusCode.Should().Be(HttpStatusCode.Created);
        var otherId = (await otherThread.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var inbox = await InboxAsync(_h.Member);

        inbox.Should().HaveCount(2);
        var shared = inbox.Single(n => n.GetProperty("documentId").GetGuid() == otherDoc);
        shared.GetProperty("kind").GetString().Should().Be("Mention");
        shared.GetProperty("url").GetString().Should().Be($"/shared/d/{otherDoc}?panel=comments&thread={otherId}");
        shared.GetProperty("place").GetString().Should().Be("Other", "the sentence names the document");
        shared.GetProperty("by").GetString().Should().Be(_h.Outsider.DisplayName);
        shared.GetProperty("text").GetString().Should().Be($"{_h.Outsider.DisplayName} mentioned you in Competitor brief");
        var own = inbox.Single(n => n.GetProperty("documentId").GetGuid() == acmeDoc);
        own.GetProperty("url").GetString().Should().Be($"/w/{_h.Acme.Slug}/d/{acmeDoc}?panel=comments&thread={acmeThread}");
        own.GetProperty("place").GetString().Should().Be("Acme");
    }

    [Fact]
    public async Task MarkingRead_ReadsOnlyTheCallersOwn_TheseOrAll()
    {
        var doc = await _h.DocumentAsync();
        var (older, newer) = (Add(_h.Member, doc, NotificationKind.SectionFailing, 10), Add(_h.Member, doc, NotificationKind.SectionStale, 5));
        var theirs = Add(_h.Admin, doc, NotificationKind.SectionFailing, 1);

        var some = await _h.As(_h.Member).PostAsJsonAsync("/api/notifications/read", new { ids = new[] { older.Id, theirs.Id } });

        some.StatusCode.Should().Be(HttpStatusCode.NoContent);
        theirs.ReadAt.Should().BeNull("another person's notification isn't the caller's to read");
        (await InboxAsync(_h.Member)).Select(n => n.GetProperty("readAt").ValueKind).Should().Equal(JsonValueKind.Null, JsonValueKind.String);
        (await InboxAsync(_h.Member, "?unread=true")).Single().GetProperty("id").GetGuid().Should().Be(newer.Id);

        (await _h.As(_h.Member).PostAsJsonAsync("/api/notifications/read", new { })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await InboxAsync(_h.Member, "?unread=true")).Should().BeEmpty();
        theirs.ReadAt.Should().BeNull();
        (await _h.Anonymous().GetAsync("/api/notifications")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheNumber_IsWhatCameSinceThePersonLastLooked()
    {
        var doc = await _h.DocumentAsync();
        Add(_h.Member, doc, NotificationKind.SectionFailing, 10);
        Add(_h.Member, doc, NotificationKind.SectionStale, 5).MarkRead(DateTime.UtcNow);
        (await CountAsync(_h.Member)).Should().Be(1, "the other one is read");

        (await _h.As(_h.Member).PostAsync("/api/notifications/seen", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountAsync(_h.Member)).Should().Be(0);
        (await InboxAsync(_h.Member, "?unread=true")).Should().ContainSingle("seeing the list doesn't open what is in it");

        Add(_h.Member, doc, NotificationKind.ReviewDue, -1);
        (await CountAsync(_h.Member)).Should().Be(1);
    }

    [Fact]
    public async Task TheInbox_ComesInPages_OfTheKindsAskedFor()
    {
        var doc = await _h.DocumentAsync();
        for (var i = 1; i <= 52; i++)
            Add(_h.Member, doc, NotificationKind.SectionFailing, i);
        Add(_h.Member, doc, NotificationKind.ReviewDue, 0, "Competitor brief is due for review", "Never verified.");

        var first = await PageAsync(_h.Member);
        var second = await PageAsync(_h.Member, $"?cursor={first.GetProperty("nextCursor").GetString()}");

        first.GetProperty("items").GetArrayLength().Should().Be(50);
        second.GetProperty("items").GetArrayLength().Should().Be(3);
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray())
            .Select(n => n.GetProperty("id").GetGuid()).Should().OnlyHaveUniqueItems();
        var due = (await InboxAsync(_h.Member, "?kind=ReviewDue,ReviewRequested")).Should().ContainSingle().Subject;
        (due.GetProperty("quote").GetString(), due.GetProperty("place").GetString()).Should().Be(("Never verified.", "Acme"));
        var failed = first.GetProperty("items")[1];
        (failed.GetProperty("quote").ValueKind, failed.GetProperty("by").ValueKind).Should().Be((JsonValueKind.Null, JsonValueKind.Null));
        failed.GetProperty("place").GetString().Should().Be("Competitor brief · Acme", "the sentence doesn't name the document");

        (await _h.As(_h.Member).GetAsync("/api/notifications?kind=Rumour")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Member).GetAsync("/api/notifications?cursor=nonsense")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task APageOfHiddenOnes_IsPassedOver()
    {
        var doc = await _h.DocumentAsync();
        for (var i = 1; i <= 50; i++)
            Add(_h.Viewer, doc, NotificationKind.ChangesWaiting, i);
        var shared = Add(_h.Viewer, doc, NotificationKind.ShareInvitation, 60);

        (await InboxAsync(_h.Viewer)).Single().GetProperty("id").GetGuid().Should().Be(shared.Id);
        (await CountAsync(_h.Viewer)).Should().Be(1);
    }

    [Fact]
    public async Task ADirectShare_IsAShareInvitation_AndARedeemedLinkIsNot()
    {
        var doc = await _h.Live.CreateDocumentAsync(as_: _h.Owner);
        var outsider = _h.Outsider;

        var shared = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"documents/{doc}/shares"), new { userId = outsider.Id, access = "Comment" });

        shared.StatusCode.Should().Be(HttpStatusCode.Created, await shared.Content.ReadAsStringAsync());
        var told = _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.ShareInvitation).Subject;
        (told.UserId, told.DocumentId, told.ActorUserId, told.ThreadId).Should().Be((outsider.Id, doc, _h.Owner.Id, (Guid?)null));
        told.Title.Should().Be("Olivia shared Competitor brief with you");
        told.Body.Should().Be("You can view and comment on it.");
        var inbox = (await InboxAsync(outsider)).Single();
        inbox.GetProperty("url").GetString().Should().Be($"/shared/d/{doc}", "a guest opens it under /shared");

        var link = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{doc}/link"), new { access = "View" });
        link.StatusCode.Should().Be(HttpStatusCode.OK, await link.Content.ReadAsStringAsync());
        var token = (await link.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!.Split('/')[^1];
        (await _h.As(_h.GuestViewer).PostAsync($"/api/links/{token}/redeem", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Notifications.Notifications.Should().NotContain(n => n.UserId == _h.GuestViewer.Id && n.Kind == NotificationKind.ShareInvitation);
    }

    [Fact]
    public async Task LiveSectionKinds_StillNeedEditNow()
    {
        var doc = await _h.DocumentAsync();
        Add(_h.Member, doc, NotificationKind.SectionStale, 1);
        Add(_h.Member, doc, NotificationKind.ShareInvitation, 1);

        (await InboxAsync(_h.Member)).Should().HaveCount(2);
        _h.Live.Factory.Workspaces.Members.Single(m => m.WorkspaceId == _h.Acme.Id && m.UserId == _h.Member.Id)
            .SetRole(Arxtic.Domain.Workspaces.WorkspaceRole.Viewer);
        (await InboxAsync(_h.Member)).Select(n => n.GetProperty("kind").GetString()).Should().Equal("ShareInvitation");
    }

    [Fact]
    public async Task AnEmailTellsWhatConcernsAPerson_AndTheyMaySeeNow()
    {
        var (doc, hidden) = (await _h.DocumentAsync(by: _h.Owner), await _h.Live.CreateDocumentAsync(as_: _h.Owner));
        var asked = Add(_h.GuestCommenter, doc, NotificationKind.CommentReply, minutesAgo: 30, title: "Max replied", body: "Is $12 right?");
        Add(_h.GuestCommenter, hidden, NotificationKind.Mention, minutesAgo: 20);
        Add(_h.GuestCommenter, doc, NotificationKind.CommentReply, minutesAgo: 60).MarkRead(DateTime.UtcNow);
        Add(_h.GuestCommenter, doc, NotificationKind.CommentReply, minutesAgo: 60 * 24 * 3);
        Add(_h.Owner, doc, NotificationKind.ChangesWaiting, minutesAgo: 30);
        Add(_h.Owner, doc, NotificationKind.SectionStale, minutesAgo: 30);
        var repair = Add(_h.Member, doc, NotificationKind.SourceUnreadable, minutesAgo: 30);
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow);
        await using var scope = _h.Live.Factory.Services.CreateAsyncScope();
        var unseen = ActivatorUtilities.CreateInstance<UnseenNotifications>(scope.ServiceProvider);

        (await unseen.PeopleAsync(from, to, default)).Select(p => p.Sub).Should().BeEquivalentTo([_h.GuestCommenter.Sub, _h.Member.Sub]);
        var item = (await unseen.ReadAsync(_h.GuestCommenter.Sub, from, to, default)).Should().ContainSingle().Subject;
        (item.Id, item.Text, item.Quote, item.Url).Should().Be((asked.Id, "Max replied", "Is $12 right?", $"/shared/d/{doc}"));

        await unseen.SetMailedAsync(_h.Member.Sub, to, default);
        (await unseen.PeopleAsync(from, to, default)).Single(p => p.Sub == _h.Member.Sub).Should()
            .Be(new NotificationReader(_h.Member.Sub, repair.CreatedAt, null, to));
    }
}
