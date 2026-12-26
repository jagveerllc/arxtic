using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.LiveSections;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Reactions and assigned threads through the API (CONTRACTS C19.8): reactions counted once per person and reaction,
/// for people who can comment, on comments still there, telling nobody; threads assigned to someone who can comment,
/// who is told, may resolve them, and sees them reopened when assigned again.
/// </summary>
public sealed class CommentActionsApiTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Reactions_AreCountedOncePerPerson_InTheOfferedOrder_AndTakenAway()
    {
        var doc = await _h.DocumentAsync();
        var comment = FirstComment(await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Is this the new price?")));

        (await ReactAsync(_h.Member, comment, "heart")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReactAsync(_h.Owner, comment, "thumbs-up")).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await ReactAsync(_h.Owner, comment, "thumbs-up");
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        var shared = await _h.As(_h.GuestCommenter).PutAsync(CollaborationApiHarness.Shared($"comments/{comment}/reactions/thumbs-up"), null);
        shared.StatusCode.Should().Be(HttpStatusCode.OK, await shared.Content.ReadAsStringAsync());

        var seenByOwner = Reactions(await ListedCommentAsync(_h.Owner, doc));
        seenByOwner.Select(r => r.GetProperty("reaction").GetString()).Should().Equal("thumbs-up", "heart");
        var thumbs = seenByOwner[0];
        thumbs.GetProperty("count").GetInt32().Should().Be(2, "adding it twice counts once");
        thumbs.GetProperty("reacted").GetBoolean().Should().BeTrue();
        thumbs.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().BeEquivalentTo("Olivia", "Gwen");
        seenByOwner[1].GetProperty("reacted").GetBoolean().Should().BeFalse("Max added the heart");

        var removed = await _h.As(_h.Owner).DeleteAsync(_h.Url($"comments/{comment}/reactions/thumbs-up"));
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await removed.Content.ReadFromJsonAsync<JsonElement>();
        var left = Reactions(view).Single(r => r.GetProperty("reaction").GetString() == "thumbs-up");
        left.GetProperty("count").GetInt32().Should().Be(1);
        left.GetProperty("reacted").GetBoolean().Should().BeFalse();
        (await _h.As(_h.Owner).DeleteAsync(_h.Url($"comments/{comment}/reactions/thumbs-up"))).StatusCode
            .Should().Be(HttpStatusCode.OK, "taking away a reaction that isn't there changes nothing");
        _h.Notifications.Notifications.Should().NotContain(n => n.UserId == _h.Member.Id, "reactions tell nobody");
    }

    [Fact]
    public async Task Reactions_NeedCommentLevel_AKnownReaction_AndACommentStillThere()
    {
        var doc = await _h.DocumentAsync();
        var comment = FirstComment(await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Price check")));

        (await ReactAsync(_h.Viewer, comment, "heart")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.GuestViewer).PutAsync(CollaborationApiHarness.Shared($"comments/{comment}/reactions/heart"), null)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).PutAsync(CollaborationApiHarness.Shared($"comments/{comment}/reactions/heart"), null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await ReactAsync(_h.Owner, comment, "rocket")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReactAsync(_h.Owner, comment, "Heart")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "keys are exact");

        (await ReactAsync(_h.Owner, comment, "eyes")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _h.As(_h.Member).DeleteAsync(_h.Url($"comments/{comment}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Comments.Reactions.Should().BeEmpty("a deleted comment's reactions go with its text");
        (await ReactAsync(_h.Owner, comment, "eyes")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        Reactions(await ListedCommentAsync(_h.Owner, doc)).Should().BeEmpty();
    }

    [Fact]
    public async Task AnAssignedThread_TellsTheAssignee_WhoMayResolveIt()
    {
        var doc = await _h.DocumentAsync();
        var thread = await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Can you check the new price?"));
        var id = thread.GetProperty("id").GetGuid();

        (await ResolveAsync(_h.GuestCommenter, id)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "Gwen didn't start it");
        var response = await AssignAsync(_h.Member, id, _h.GuestCommenter.Id);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        view.GetProperty("assignee").GetProperty("id").GetGuid().Should().Be(_h.GuestCommenter.Id);
        view.GetProperty("assignee").GetProperty("isGuest").GetBoolean().Should().BeTrue();
        view.GetProperty("assignedBy").GetProperty("name").GetString().Should().Be("Max");
        view.GetProperty("assignedAt").ValueKind.Should().Be(JsonValueKind.String);

        var told = _h.Notifications.Notifications.Should().ContainSingle(n => n.UserId == _h.GuestCommenter.Id).Which;
        told.Kind.Should().Be(NotificationKind.CommentAssigned);
        told.ThreadId.Should().Be(id);
        told.Title.Should().Be("Max assigned you a comment in Competitor brief");
        told.Body.Should().Be("Can you check the new price?");
        told.ActorUserId.Should().Be(_h.Member.Id);

        var listed = await _h.As(_h.GuestCommenter).GetFromJsonAsync<JsonElement>(CollaborationApiHarness.Shared($"documents/{doc}/comments"));
        listed.GetProperty("items").EnumerateArray().Single().GetProperty("canResolve").GetBoolean().Should().BeTrue("the assignee may resolve it");
        (await ResolveAsync(_h.GuestCommenter, id)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AssigningAResolvedThread_OpensIt_AndAssigningTheSamePersonAgain_ChangesNothing()
    {
        var doc = await _h.DocumentAsync();
        var id = (await _h.StartThreadAsync(_h.Owner, doc, _h.AnchoredOn(doc, "Done?"))).GetProperty("id").GetGuid();
        (await ResolveAsync(_h.Owner, id)).StatusCode.Should().Be(HttpStatusCode.OK);

        var reopened = await (await AssignAsync(_h.Owner, id, _h.Member.Id)).Content.ReadFromJsonAsync<JsonElement>();
        reopened.GetProperty("status").GetString().Should().Be("Open");
        reopened.GetProperty("resolvedBy").ValueKind.Should().Be(JsonValueKind.Null);

        var count = _h.Notifications.Notifications.Count;
        (await AssignAsync(_h.Owner, id, _h.Member.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Notifications.Notifications.Count.Should().Be(count, "nothing changed");

        var mine = await (await AssignAsync(_h.Member, id, _h.Member.Id)).Content.ReadFromJsonAsync<JsonElement>();
        mine.GetProperty("assignedBy").GetProperty("name").GetString().Should().Be("Olivia", "taking your own assignment changes nothing");

        var off = await (await AssignAsync(_h.Member, id, null)).Content.ReadFromJsonAsync<JsonElement>();
        off.GetProperty("assignee").ValueKind.Should().Be(JsonValueKind.Null);
        off.GetProperty("assignedBy").ValueKind.Should().Be(JsonValueKind.Null);
        off.GetProperty("status").GetString().Should().Be("Open");

        await AssignAsync(_h.Owner, id, _h.Owner.Id);
        _h.Notifications.Notifications.Should().NotContain(n => n.UserId == _h.Owner.Id && n.Kind == NotificationKind.CommentAssigned,
            "nobody is told about what they assigned themselves");
    }

    [Fact]
    public async Task Threads_AreAssignedOnly_ToPeopleWhoCanComment_ByPeopleWhoCanComment()
    {
        var doc = await _h.DocumentAsync();
        var id = (await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Who owns this?"))).GetProperty("id").GetGuid();

        foreach (var nobody in new[] { _h.GuestViewer.Id, _h.Viewer.Id, _h.Outsider.Id, Guid.NewGuid() })
            await CollaborationApiHarness.ExpectProblemAsync(await AssignAsync(_h.Owner, id, nobody), (HttpStatusCode)422, "invalid-comment");
        (await AssignAsync(_h.Viewer, id, _h.Member.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _h.As(_h.Outsider).PutAsJsonAsync(CollaborationApiHarness.Shared($"comment-threads/{id}/assignee"), new { userId = _h.Member.Id }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"comment-threads/{id}/assignee"), new { userId = Guid.Empty })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        _h.Comments.Threads.Single().AssignedToUserId.Should().BeNull();
        _h.Notifications.Notifications.Should().NotContain(n => n.Kind == NotificationKind.CommentAssigned);
    }

    private Task<HttpResponseMessage> ReactAsync(Arxtic.Domain.Users.User user, Guid comment, string reaction) =>
        _h.As(user).PutAsync(_h.RouteFor(user, $"comments/{comment}/reactions/{reaction}"), null);

    private Task<HttpResponseMessage> ResolveAsync(Arxtic.Domain.Users.User user, Guid thread) =>
        _h.As(user).PostAsync(_h.RouteFor(user, $"comment-threads/{thread}/resolve"), null);

    private Task<HttpResponseMessage> AssignAsync(Arxtic.Domain.Users.User user, Guid thread, Guid? assignee) =>
        _h.As(user).PutAsJsonAsync(_h.RouteFor(user, $"comment-threads/{thread}/assignee"), new { userId = assignee });

    private async Task<JsonElement> ListedCommentAsync(Arxtic.Domain.Users.User user, Guid doc)
    {
        var threads = await _h.As(user).GetFromJsonAsync<JsonElement>(_h.RouteFor(user, $"documents/{doc}/comments"));
        return threads.GetProperty("items").EnumerateArray().Single().GetProperty("comments").EnumerateArray().First();
    }

    private static Guid FirstComment(JsonElement thread) => thread.GetProperty("comments").EnumerateArray().First().GetProperty("id").GetGuid();

    private static JsonElement[] Reactions(JsonElement comment) => comment.GetProperty("reactions").EnumerateArray().ToArray();
}
