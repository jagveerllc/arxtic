using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Comment threads through the API (CONTRACTS C19.5): starting anchored and document-level threads (the collab service
/// marks the range; anchor-moved, a retried 503 and an unreachable service), replies, editing and deleting comments,
/// resolving and reopening, deleting threads, Detached anchors, paging, and the rate limit.
/// </summary>
public sealed class CommentsApiTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task AnAnchoredThread_IsMarkedByTheCollabService_AndListedWithItsAnchor()
    {
        var doc = await _h.DocumentAsync();

        var thread = await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Is this the new price?"));

        var block = _h.Collab.BlockWith(doc, "Starter");
        thread.GetProperty("status").GetString().Should().Be("Open");
        thread.GetProperty("documentId").GetGuid().Should().Be(doc);
        var anchor = thread.GetProperty("anchor");
        anchor.GetProperty("quote").GetString().Should().Be("Starter");
        anchor.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).Should().Equal(block);
        anchor.GetProperty("state").GetString().Should().Be("Anchored");
        thread.GetProperty("createdBy").GetProperty("id").GetGuid().Should().Be(_h.Member.Id);
        thread.GetProperty("createdBy").GetProperty("isGuest").GetBoolean().Should().BeFalse();
        thread.GetProperty("canResolve").GetBoolean().Should().BeTrue();
        var comment = thread.GetProperty("comments").EnumerateArray().Single();
        comment.GetProperty("body").GetString().Should().Be("Is this the new price?");
        comment.GetProperty("deleted").GetBoolean().Should().BeFalse();
        var id = thread.GetProperty("id").GetGuid();
        _h.Collab.Calls.Should().Contain($"comment-add {doc} {id}");
        _h.Collab.StoredThreadsOf(doc)!.Threads.Should().ContainSingle(t => t.ThreadId == id);

        var listed = await ListAsync(_h.Owner, doc);
        listed.Should().ContainSingle().Which.GetProperty("id").GetGuid().Should().Be(id);
    }

    [Fact]
    public async Task ADocumentLevelThread_HasNoAnchor_AndNeverCallsTheCollabService()
    {
        var doc = await _h.DocumentAsync();

        var thread = await _h.StartThreadAsync(_h.Member, doc, new { anchor = (object?)null, body = "Overall this reads well." });

        thread.GetProperty("anchor").ValueKind.Should().Be(JsonValueKind.Null);
        _h.Collab.Calls.Should().NotContain(c => c.StartsWith("comment-add", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TextThatChangedUnderTheAnchor_Is409AnchorMoved_AndLeavesNoThread()
    {
        var doc = await _h.DocumentAsync();
        var body = _h.AnchoredOn(doc, "Hmm");
        _h.Collab.Edit(doc, _h.Collab.BlockWith(doc, "Starter"), "Basic is $12");

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"), body);

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.Conflict, "anchor-moved");
        _h.Comments.Threads.Should().BeEmpty("the row is deleted, so the editor can retry with fresh points");
    }

    [Fact]
    public async Task A503FromTheCollabService_IsSentAgainWithTheSameThreadId()
    {
        var doc = await _h.DocumentAsync();
        _h.Collab.FailNext["AddComment"] = new CollabUnavailableException("The collab service answered 503.");

        var thread = await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Retry me"));

        var id = thread.GetProperty("id").GetGuid();
        thread.GetProperty("anchor").GetProperty("state").GetString().Should().Be("Anchored");
        _h.Collab.StoredThreadsOf(doc)!.Threads.Should().ContainSingle(t => t.ThreadId == id);
        _h.Comments.Threads.Should().ContainSingle(t => t.Id == id);
    }

    [Fact]
    public async Task AnUnreachableCollabService_Is502_AndLeavesNoThread()
    {
        var doc = await _h.DocumentAsync();
        _h.Collab.FailAlways["AddComment"] = new CollabUnavailableException("The collab service can't be reached.");

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"), _h.AnchoredOn(doc, "Lost"));

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.BadGateway, "collab-unavailable");
        _h.Comments.Threads.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAnchorTheCollabServiceCantUse_Is422InvalidComment()
    {
        var doc = await _h.DocumentAsync();
        var block = _h.Collab.BlockWith(doc, "Starter");

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"),
            new { anchor = new { start = new { block, offset = 5 }, end = new { block, offset = 2 }, quote = "x" }, body = "Backwards" });

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.UnprocessableEntity, "invalid-comment");
        _h.Comments.Threads.Should().BeEmpty();
        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"),
                new { anchor = new { start = new { block, offset = -1 }, end = new { block, offset = 2 }, quote = "x" }, body = "Bad" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a negative offset never reaches the collab service");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AnEmptyBody_Is422(string body)
    {
        var doc = await _h.DocumentAsync();

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"), new { body });

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.UnprocessableEntity, "invalid-comment");
    }

    [Fact]
    public async Task ABodyOver10000Characters_Is422()
    {
        var doc = await _h.DocumentAsync();

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"), new { body = new string('a', 10_001) });

        await CollaborationApiHarness.ExpectProblemAsync(response, HttpStatusCode.UnprocessableEntity, "invalid-comment");
    }

    [Fact]
    public async Task AThreadOnASuggestion_IsTiedToIt_AndAnotherDocumentsSuggestionIsNotFound()
    {
        var doc = await _h.DocumentAsync();
        var suggestion = Arxtic.Domain.LiveSections.Suggestion.ForPerson(Guid.NewGuid(), _h.Acme.Id, doc, _h.Member.Id, "Max", DateTime.UtcNow);
        _h.Live.Store.Suggestions.Add(suggestion);
        var elsewhere = await _h.DocumentAsync();

        var thread = await _h.StartThreadAsync(_h.GuestCommenter, doc, new { suggestionId = suggestion.Id, body = "Why this change?" });
        var wrong = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{elsewhere}/comments"),
            new { suggestionId = suggestion.Id, body = "Why?" });

        thread.GetProperty("suggestionId").GetGuid().Should().Be(suggestion.Id);
        wrong.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AReply_ToAResolvedThread_ReopensIt()
    {
        var doc = await _h.DocumentAsync();
        var thread = (await _h.StartThreadAsync(_h.Member, doc, new { body = "Check the dates" })).GetProperty("id").GetGuid();
        (await _h.As(_h.Member).PostAsync(_h.Url($"comment-threads/{thread}/resolve"), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var reply = await _h.ReplyAsync(_h.GuestCommenter, thread, "One is still wrong.");

        reply.GetProperty("threadId").GetGuid().Should().Be(thread);
        reply.GetProperty("author").GetProperty("isGuest").GetBoolean().Should().BeTrue();
        var listed = (await ListAsync(_h.Member, doc)).Single();
        listed.GetProperty("status").GetString().Should().Be("Open");
        listed.GetProperty("resolvedBy").ValueKind.Should().Be(JsonValueKind.Null);
        listed.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("body").GetString())
            .Should().Equal("Check the dates", "One is still wrong.");
    }

    [Fact]
    public async Task AReplyThatLosesARaceWithAResolve_IsSavedOnTheNewerThread()
    {
        var doc = await _h.DocumentAsync();
        var thread = (await _h.StartThreadAsync(_h.Member, doc, new { body = "First" })).GetProperty("id").GetGuid();
        _h.Comments.ConflictOnNextSave = true;

        await _h.ReplyAsync(_h.Owner, thread, "Second");

        _h.Comments.Threads.Single().Comments.Select(c => c.Body).Should().Equal("First", "Second");
    }

    [Fact]
    public async Task OnlyItsAuthor_EditsAComment_WhileTheyMayStillComment()
    {
        var doc = await _h.DocumentAsync();
        var thread = await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Typo here" });
        var comment = thread.GetProperty("comments")[0].GetProperty("id").GetGuid();

        var edited = await _h.As(_h.GuestCommenter).PutAsJsonAsync(CollaborationApiHarness.Shared($"comments/{comment}"), new { body = "Typo there" });
        var byOwner = await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"comments/{comment}"), new { body = "Not mine" });
        _h.Grants.Grant(_h.GuestCommenter, doc, DocumentAccessLevel.View);
        var afterLowered = await _h.As(_h.GuestCommenter).PutAsJsonAsync(CollaborationApiHarness.Shared($"comments/{comment}"), new { body = "Again" });

        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());
        var view = await edited.Content.ReadFromJsonAsync<JsonElement>();
        view.GetProperty("body").GetString().Should().Be("Typo there");
        view.GetProperty("editedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        byOwner.StatusCode.Should().Be(HttpStatusCode.Forbidden, "even an editor can't change someone else's words");
        afterLowered.StatusCode.Should().Be(HttpStatusCode.Forbidden, "View can't comment");
    }

    [Fact]
    public async Task DeletingAComment_ClearsIt_ForItsAuthorOrAnEditor_AndNobodyElse()
    {
        var doc = await _h.DocumentAsync();
        var thread = await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = $"Ask {CollaborationApiHarness.Mention(_h.Member)}" });
        var threadId = thread.GetProperty("id").GetGuid();
        var first = thread.GetProperty("comments")[0].GetProperty("id").GetGuid();
        var second = (await _h.ReplyAsync(_h.Member, threadId, "On it")).GetProperty("id").GetGuid();

        var byOtherCommenter = await _h.As(_h.GuestCommenter).DeleteAsync(CollaborationApiHarness.Shared($"comments/{second}"));
        var byAuthor = await _h.As(_h.GuestCommenter).DeleteAsync(CollaborationApiHarness.Shared($"comments/{first}"));
        var again = await _h.As(_h.GuestCommenter).DeleteAsync(CollaborationApiHarness.Shared($"comments/{first}"));
        var byEditor = await _h.As(_h.Owner).DeleteAsync(_h.Url($"comments/{second}"));

        byOtherCommenter.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        byAuthor.StatusCode.Should().Be(HttpStatusCode.NoContent);
        again.StatusCode.Should().Be(HttpStatusCode.NoContent);
        byEditor.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var comments = (await ListAsync(_h.Member, doc)).Single().GetProperty("comments").EnumerateArray().ToList();
        comments.Should().HaveCount(2, "deleted comments keep their place");
        comments.Should().AllSatisfy(c =>
        {
            c.GetProperty("deleted").GetBoolean().Should().BeTrue();
            c.GetProperty("body").GetString().Should().BeEmpty();
            c.GetProperty("mentions").GetArrayLength().Should().Be(0);
        });
        (await _h.As(_h.GuestCommenter).PutAsJsonAsync(CollaborationApiHarness.Shared($"comments/{first}"), new { body = "Back" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ResolvingIsForTheAuthorOrAnEditor_ReopeningForAnyCommenter()
    {
        var doc = await _h.DocumentAsync();
        var byMember = (await _h.StartThreadAsync(_h.Member, doc, new { body = "Mine" })).GetProperty("id").GetGuid();
        var byGuest = (await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Gwen's" })).GetProperty("id").GetGuid();

        var guestResolvesMember = await _h.As(_h.GuestCommenter).PostAsync(CollaborationApiHarness.Shared($"comment-threads/{byMember}/resolve"), null);
        var guestResolvesOwn = await _h.As(_h.GuestCommenter).PostAsync(CollaborationApiHarness.Shared($"comment-threads/{byGuest}/resolve"), null);
        var ownerResolves = await _h.As(_h.Owner).PostAsync(_h.Url($"comment-threads/{byMember}/resolve"), null);
        var twice = await _h.As(_h.Owner).PostAsync(_h.Url($"comment-threads/{byMember}/resolve"), null);
        var guestReopens = await _h.As(_h.GuestCommenter).PostAsync(CollaborationApiHarness.Shared($"comment-threads/{byMember}/reopen"), null);

        guestResolvesMember.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        guestResolvesOwn.StatusCode.Should().Be(HttpStatusCode.OK);
        ownerResolves.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolved = await ownerResolves.Content.ReadFromJsonAsync<JsonElement>();
        resolved.GetProperty("status").GetString().Should().Be("Resolved");
        resolved.GetProperty("resolvedBy").GetProperty("id").GetGuid().Should().Be(_h.Owner.Id);
        resolved.GetProperty("resolvedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        twice.StatusCode.Should().Be(HttpStatusCode.OK);
        guestReopens.StatusCode.Should().Be(HttpStatusCode.OK);
        (await guestReopens.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Open");
        (await ListAsync(_h.GuestCommenter, doc, shared: true)).Single(t => t.GetProperty("id").GetGuid() == byMember)
            .GetProperty("canResolve").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task DeletingAThread_IsForItsAuthorBeforeOthersReply_OrAnEditor_AndRemovesItsMarks()
    {
        var doc = await _h.DocumentAsync();
        var alone = (await _h.StartThreadAsync(_h.GuestCommenter, doc, _h.AnchoredOn(doc, "Drop this"))).GetProperty("id").GetGuid();
        var answered = (await _h.StartThreadAsync(_h.GuestCommenter, doc, new { body = "Keep this" })).GetProperty("id").GetGuid();
        await _h.ReplyAsync(_h.Member, answered, "Answered");

        var authorAlone = await _h.As(_h.GuestCommenter).DeleteAsync(CollaborationApiHarness.Shared($"comment-threads/{alone}"));
        var authorAnswered = await _h.As(_h.GuestCommenter).DeleteAsync(CollaborationApiHarness.Shared($"comment-threads/{answered}"));
        var otherMember = await _h.As(_h.Viewer).DeleteAsync(_h.Url($"comment-threads/{answered}"));
        var editor = await _h.As(_h.Member).DeleteAsync(_h.Url($"comment-threads/{answered}"));

        authorAlone.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Collab.Calls.Should().Contain($"comment-remove {doc} {alone}");
        _h.Collab.StoredThreadsOf(doc)!.Threads.Should().BeEmpty();
        authorAnswered.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        otherMember.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a Viewer can't comment");
        editor.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Comments.Threads.Should().BeEmpty();
        _h.Collab.Calls.Should().NotContain($"comment-remove {doc} {answered}", "a document-level thread has no marks");
    }

    [Fact]
    public async Task AThreadWhoseTextIsGone_IsDetached_AndAnchoredAgainWhenItComesBack()
    {
        var doc = await _h.DocumentAsync();
        var thread = (await _h.StartThreadAsync(_h.Member, doc, _h.AnchoredOn(doc, "Gone soon"))).GetProperty("id").GetGuid();
        var block = _h.Collab.BlockWith(doc, "Starter");
        await Task.Delay(20);

        _h.Collab.SetThreadPresent(doc, thread, blocks: null);
        var detached = (await ListAsync(_h.Member, doc)).Single().GetProperty("anchor");
        _h.Collab.SetThreadPresent(doc, thread, [block]);
        var back = (await ListAsync(_h.Member, doc)).Single().GetProperty("anchor");

        detached.GetProperty("state").GetString().Should().Be("Detached");
        detached.GetProperty("quote").GetString().Should().Be("Starter", "it keeps its stored quote");
        back.GetProperty("state").GetString().Should().Be("Anchored");
        _h.Comments.Threads.Single().AnchorState.Should().Be(CommentAnchorState.Anchored);
    }

    [Fact]
    public async Task Threads_ArePaged_NewestActivityFirst_AndFilteredByStatus()
    {
        var doc = await _h.DocumentAsync();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 105; i++)
        {
            var thread = CommentThread.Start(Guid.NewGuid(), _h.Acme.Id, doc, _h.Member.Id, anchored: false, null, null, now.AddMinutes(-i));
            thread.AddComment(_h.Member.Id, $"Thread {i}", now.AddMinutes(-i));
            if (i % 10 == 0)
                thread.Resolve(_h.Member.Id, now.AddMinutes(-i));
            _h.Comments.Threads.Add(thread);
        }

        var first = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/comments?limit=100"));
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/comments?limit=100&cursor={cursor}"));
        var resolved = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/comments?status=Resolved"));
        var bad = await _h.As(_h.Member).GetAsync(_h.Url($"documents/{doc}/comments?cursor=nonsense"));

        var page = first.GetProperty("items");
        page.GetArrayLength().Should().Be(100);
        page[0].GetProperty("comments")[0].GetProperty("body").GetString().Should().Be("Thread 0");
        second.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("comments")[0].GetProperty("body").GetString())
            .Should().Equal("Thread 100", "Thread 101", "Thread 102", "Thread 103", "Thread 104");
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        resolved.GetProperty("items").GetArrayLength().Should().Be(11);
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The31stCommentInAMinute_Is429()
    {
        var doc = await _h.DocumentAsync();
        var thread = (await _h.StartThreadAsync(_h.Member, doc, new { body = "0" })).GetProperty("id").GetGuid();
        for (var i = 1; i < 30; i++)
            await _h.ReplyAsync(_h.Member, thread, $"{i}");

        var reply = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"comment-threads/{thread}/replies"), new { body = "31" });
        var start = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/comments"), new { body = "32" });
        var someoneElse = await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"comment-threads/{thread}/replies"), new { body = "Fine" });

        await CollaborationApiHarness.ExpectProblemAsync(reply, HttpStatusCode.TooManyRequests, "rate-limited");
        start.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "starting threads and replies count together");
        someoneElse.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private async Task<IReadOnlyList<JsonElement>> ListAsync(User user, Guid documentId, bool shared = false)
    {
        var path = $"documents/{documentId}/comments";
        var response = await _h.As(user).GetAsync(shared ? CollaborationApiHarness.Shared(path) : _h.Url(path));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().ToList();
    }
}
