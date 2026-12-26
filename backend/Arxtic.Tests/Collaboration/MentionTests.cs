using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Collaboration.Comments;
using Arxtic.Application.Collaboration.Mentions;
using Arxtic.Application.Documents;
using Arxtic.Domain.LiveSections;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Mentions (CONTRACTS C19.6): comment bodies are plain text with C2 mention syntax; malformed syntax and forged IDs
/// stay text; more than 20 mentions is 422; recipients without Comment level are ignored and never revealed. Mentions in
/// a document's body are found by <see cref="DocumentMentionSweep"/>, and each person is told once per document.
/// </summary>
public sealed class MentionTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public void Parsing_ReadsUserAndDocumentMentions_AndLeavesEverythingElseAsText()
    {
        var user = Guid.NewGuid();
        var document = Guid.NewGuid();
        var body = $"Hi @[Max](arxtic-user:{user}) see @[Brief](arxtic-document:{document}). " +
                   $"Not these: @[X](arxtic-user:{user.ToString().ToUpperInvariant()}) @[Y](https://example.com) @[Z](arxtic-user:not-a-uuid) " +
                   $"@[a]b](arxtic-user:{Guid.NewGuid()}) @[line\nbreak](arxtic-user:{Guid.NewGuid()}) @Max";

        var parsed = CommentBody.Parse(body);

        parsed.UserIds.Should().Equal(user);
        parsed.DocumentIds.Should().Equal(document);
        CommentBody.PlainText(parsed.Body).Should().StartWith("Hi @Max see @Brief.");
    }

    [Fact]
    public void Labels_AreCutTo100Characters()
    {
        var id = Guid.NewGuid();

        var parsed = CommentBody.Parse($"@[{new string('a', 150)}](arxtic-user:{id})");

        parsed.Body.Should().Be($"@[{new string('a', 100)}](arxtic-user:{id})");
        parsed.UserIds.Should().Equal(id);
    }

    [Fact]
    public void MoreThan20Mentions_AreRefused_AndRepeatsCountOnce()
    {
        var twenty = string.Join(' ', Enumerable.Range(0, 20).Select(_ => $"@[p](arxtic-user:{Guid.NewGuid()})"));
        var repeated = string.Join(' ', Enumerable.Repeat($"@[p](arxtic-user:{Guid.NewGuid()})", 30));

        CommentBody.Parse(twenty).UserIds.Should().HaveCount(20);
        CommentBody.Parse(repeated).UserIds.Should().HaveCount(1);
        FluentActions.Invoking(() => CommentBody.Parse(twenty + $" @[d](arxtic-document:{Guid.NewGuid()})"))
            .Should().Throw<InvalidCommentException>();
    }

    [Fact]
    public void AnExcerpt_IsTheFirst300CharactersOfPlainText_OnOneLine()
    {
        var excerpt = CommentBody.Excerpt($"Line one\nline two @[Max](arxtic-user:{Guid.NewGuid()}) " + new string('x', 400));

        excerpt.Should().StartWith("Line one line two @Max x").And.EndWith("…");
        excerpt.Length.Should().Be(300);
    }

    [Fact]
    public async Task AMention_TellsPeopleWhoCanComment_AndIgnoresEveryoneElse_WithoutRevealingThem()
    {
        var doc = await _h.DocumentAsync();
        var nobody = Guid.NewGuid();
        var body = $"{CollaborationApiHarness.Mention(_h.GuestCommenter)} {CollaborationApiHarness.Mention(_h.Viewer)} " +
                   $"{CollaborationApiHarness.Mention(_h.GuestViewer)} {CollaborationApiHarness.Mention(_h.Outsider)} " +
                   $"@[Ghost](arxtic-user:{nobody}) {CollaborationApiHarness.Mention(_h.Member)} please look";

        var thread = await _h.StartThreadAsync(_h.Member, doc, new { body });

        var mentions = thread.GetProperty("comments")[0].GetProperty("mentions").EnumerateArray()
            .Select(m => m.GetProperty("id").GetGuid()).ToList();
        mentions.Should().BeEquivalentTo([_h.GuestCommenter.Id, _h.Member.Id],
            "a Viewer, a guest at View, someone without access and an unknown id aren't listed");
        thread.GetProperty("comments")[0].GetProperty("body").GetString().Should().Be(body, "the body keeps the text as written");
        var told = _h.Notifications.Notifications.Where(n => n.Kind == NotificationKind.Mention).ToList();
        told.Should().ContainSingle().Which.UserId.Should().Be(_h.GuestCommenter.Id, "nobody is told about their own mention");
        told[0].ThreadId.Should().Be(thread.GetProperty("id").GetGuid());
        told[0].ActorUserId.Should().Be(_h.Member.Id);
        told[0].Title.Should().Be("Max mentioned you in Competitor brief");
        told[0].Body.Should().Be("@Gwen @Vera @Gus @Otto @Ghost @Max please look");
    }

    [Fact]
    public async Task EditingAComment_TellsOnlyThePeopleItNowMentions()
    {
        var doc = await _h.DocumentAsync();
        var thread = await _h.StartThreadAsync(_h.Member, doc, new { body = $"{CollaborationApiHarness.Mention(_h.Owner)} first" });
        var comment = thread.GetProperty("comments")[0].GetProperty("id").GetGuid();
        _h.Notifications.Notifications.ForEach(n => n.MarkRead(DateTime.UtcNow));

        var edited = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"comments/{comment}"),
            new { body = $"{CollaborationApiHarness.Mention(_h.Owner)} {CollaborationApiHarness.Mention(_h.Admin)} edited" });

        edited.StatusCode.Should().Be(HttpStatusCode.OK);
        (await edited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mentions").GetArrayLength().Should().Be(2);
        var unread = _h.Notifications.Notifications.Where(n => n.ReadAt is null).ToList();
        unread.Should().ContainSingle().Which.UserId.Should().Be(_h.Admin.Id);
    }

    [Fact]
    public async Task TheSweep_StartsAtTheNewestProjection_ThenTellsEachNewlyMentionedPersonOnce()
    {
        var doc = await _h.DocumentAsync(by: _h.Owner);
        var old = DateTime.UtcNow.AddMinutes(-5);
        _h.Mentions.Projections[doc] = (old, [_h.Member.Id]);

        await _h.RunSweepAsync<DocumentMentionSweep>();
        _h.Notifications.Notifications.Should().BeEmpty("the first sweep only notes where to start");

        _h.Mentions.Projections[doc] = (old.AddMinutes(1), [_h.Member.Id, _h.GuestViewer.Id, _h.Owner.Id]);
        await _h.RunSweepAsync<DocumentMentionSweep>();
        _h.Mentions.Projections[doc] = (old.AddMinutes(2), [_h.Member.Id, _h.GuestViewer.Id, _h.Owner.Id]);
        await _h.RunSweepAsync<DocumentMentionSweep>();

        var told = _h.Notifications.Notifications.Where(n => n.Kind == NotificationKind.Mention).ToList();
        told.Select(n => n.UserId).Should().BeEquivalentTo([_h.Member.Id, _h.GuestViewer.Id],
            "View is enough for a mention in the body, and the editor isn't told about their own");
        told.Should().AllSatisfy(n =>
        {
            n.ThreadId.Should().BeNull();
            n.ActorUserId.Should().Be(_h.Owner.Id, "as mentioned by whoever last edited the document");
            n.Title.Should().Be("Olivia mentioned you in Competitor brief");
        });
    }

    [Fact]
    public async Task SomeoneWithoutAccess_IsToldWhenALaterEditFindsThemWithAccess()
    {
        var doc = await _h.DocumentAsync();
        _h.Mentions.Cursors[DocumentMentionSweep.CursorName] = new Arxtic.Domain.Collaboration.ProjectionCursor(DateTime.UnixEpoch, Guid.Empty);
        var outsider = _h.Outsider;
        _h.Mentions.Projections[doc] = (DateTime.UtcNow.AddMinutes(-3), [outsider.Id, Guid.NewGuid()]);

        await _h.RunSweepAsync<DocumentMentionSweep>();
        _h.Notifications.Notifications.Should().BeEmpty("Otto can't read it, and an unknown id is nobody");

        _h.Grants.Grant(outsider, doc, DocumentAccessLevel.View);
        _h.Mentions.Projections[doc] = (DateTime.UtcNow.AddMinutes(-2), [outsider.Id]);
        await _h.RunSweepAsync<DocumentMentionSweep>();

        _h.Notifications.Notifications.Should().ContainSingle().Which.UserId.Should().Be(outsider.Id);
    }

    [Fact]
    public async Task ADocumentInTheTrash_TellsNobody()
    {
        var doc = await _h.DocumentAsync();
        _h.Live.Documents.Documents.Single(d => d.Id == doc).MoveToTrash(DateTime.UtcNow);
        _h.Mentions.Cursors[DocumentMentionSweep.CursorName] = new Arxtic.Domain.Collaboration.ProjectionCursor(DateTime.UnixEpoch, Guid.Empty);
        _h.Mentions.Projections[doc] = (DateTime.UtcNow.AddMinutes(-3), [_h.Member.Id]);

        await _h.RunSweepAsync<DocumentMentionSweep>();

        _h.Notifications.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task MentionCandidates_ArePeopleWhoCanComment_ByNamePrefix_WithoutHandles()
    {
        var doc = await _h.DocumentAsync();

        var all = await _h.As(_h.GuestCommenter).GetFromJsonAsync<JsonElement>(CollaborationApiHarness.Shared($"documents/{doc}/mention-candidates"));
        var byPrefix = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/mention-candidates?q=ol"));

        all.EnumerateArray().Select(c => c.GetProperty("name").GetString()).Should().Equal("Ada", "Max", "Olivia");
        all.EnumerateArray().Should().AllSatisfy(c =>
        {
            c.TryGetProperty("handle", out _).Should().BeFalse();
            c.TryGetProperty("email", out _).Should().BeFalse();
        });
        byPrefix.EnumerateArray().Select(c => c.GetProperty("userId").GetGuid()).Should().Equal(_h.Owner.Id);
        var guest = await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/mention-candidates?q=gw"));
        guest.EnumerateArray().Should().ContainSingle().Which.GetProperty("isGuest").GetBoolean().Should().BeTrue();
        (await _h.As(_h.Member).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/mention-candidates?q=gus")))
            .GetArrayLength().Should().Be(0, "a guest at View can't be mentioned");
    }
}
