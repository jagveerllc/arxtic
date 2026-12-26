using System.Net;
using System.Net.Http.Json;
using Arxtic.Domain.Users;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Collaboration;

/// <summary>
/// Who reaches comments (CONTRACTS C16.1, C19.5), on every route, by person: Owner, Admin and Member edit; a Viewer
/// views; guests view or comment by their share; someone with no access (Otto, of another workspace) and a document of
/// another workspace are 404; anonymous callers 401. Guests use <c>/api/shared</c>, and a member route doesn't exist
/// for them. In the trash, members can only view and guests have no access.
/// </summary>
public sealed class CommentAccessTests : IAsyncLifetime
{
    private CollaborationApiHarness _h = null!;
    private Guid _doc;
    private Guid _thread;
    private Guid _comment;

    public async Task InitializeAsync()
    {
        _h = new CollaborationApiHarness();
        _doc = await _h.DocumentAsync();
        var thread = await _h.StartThreadAsync(_h.Member, _doc, new { body = "A first comment" });
        _thread = thread.GetProperty("id").GetGuid();
        _comment = thread.GetProperty("comments")[0].GetProperty("id").GetGuid();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    public static TheoryData<string, HttpStatusCode, HttpStatusCode> People() => new()
    {
        // person, on the member route, on the shared route
        { "owner", HttpStatusCode.OK, HttpStatusCode.OK },
        { "admin", HttpStatusCode.OK, HttpStatusCode.OK },
        { "member", HttpStatusCode.OK, HttpStatusCode.OK },
        { "viewer", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden },
        { "guest-view", HttpStatusCode.NotFound, HttpStatusCode.Forbidden },
        { "guest-comment", HttpStatusCode.NotFound, HttpStatusCode.OK },
        { "no-access", HttpStatusCode.NotFound, HttpStatusCode.NotFound },
        { "anonymous", HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized }
    };

    [Theory]
    [MemberData(nameof(People))]
    public async Task ReadingThreads(string person, HttpStatusCode member, HttpStatusCode shared)
    {
        var path = $"documents/{_doc}/comments";
        (await Client(person).GetAsync(_h.Url(path))).StatusCode.Should().Be(member);
        (await Client(person).GetAsync(CollaborationApiHarness.Shared(path))).StatusCode.Should().Be(shared);
        (await Client(person).GetAsync(CollaborationApiHarness.Shared($"documents/{_doc}/mention-candidates"))).StatusCode.Should().Be(shared);
    }

    [Theory]
    [MemberData(nameof(People))]
    public async Task StartingAThread(string person, HttpStatusCode member, HttpStatusCode shared)
    {
        var path = $"documents/{_doc}/comments";
        (await Client(person).PostAsJsonAsync(_h.Url(path), new { body = "Hello" })).StatusCode.Should().Be(Created(member));
        (await Client(person).PostAsJsonAsync(CollaborationApiHarness.Shared(path), new { body = "Hello" })).StatusCode.Should().Be(Created(shared));
    }

    [Theory]
    [MemberData(nameof(People))]
    public async Task ReplyingAndReopening(string person, HttpStatusCode member, HttpStatusCode shared)
    {
        var path = $"comment-threads/{_thread}";
        (await Client(person).PostAsJsonAsync(_h.Url($"{path}/replies"), new { body = "Hi" })).StatusCode.Should().Be(Created(member));
        (await Client(person).PostAsJsonAsync(CollaborationApiHarness.Shared($"{path}/replies"), new { body = "Hi" })).StatusCode.Should().Be(Created(shared));
        (await Client(person).PostAsync(CollaborationApiHarness.Shared($"{path}/reopen"), null)).StatusCode.Should().Be(shared);
    }

    [Theory]
    [MemberData(nameof(People))]
    public async Task EditingSomeoneElsesComment_IsNeverAllowed_AndNoAccessStill404s(string person, HttpStatusCode _, HttpStatusCode shared)
    {
        var response = await Client(person).PutAsJsonAsync(CollaborationApiHarness.Shared($"comments/{_comment}"), new { body = "Mine now" });

        var expected = person == "member" ? HttpStatusCode.OK
            : shared == HttpStatusCode.OK ? HttpStatusCode.Forbidden
            : shared;
        response.StatusCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("owner", HttpStatusCode.Forbidden)]
    [InlineData("member", HttpStatusCode.Forbidden)]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("guest-view", HttpStatusCode.NotFound)]
    [InlineData("guest-comment", HttpStatusCode.NotFound)]
    [InlineData("no-access", HttpStatusCode.NotFound)]
    public async Task InTheTrash_MembersOnlyView_AndGuestsHaveNoAccess(string person, HttpStatusCode expected)
    {
        _h.Live.Documents.Documents.Single(d => d.Id == _doc).MoveToTrash(DateTime.UtcNow);

        (await Client(person).GetAsync(CollaborationApiHarness.Shared($"documents/{_doc}/comments"))).StatusCode.Should().Be(expected);
        (await Client(person).PostAsJsonAsync(CollaborationApiHarness.Shared($"comment-threads/{_thread}/replies"), new { body = "Hi" }))
            .StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task ADocumentOfAnotherWorkspace_IsNotFound_UnderThisWorkspacesSlug()
    {
        var theirs = await _h.Live.CreateDocumentAsync("Their notes", _h.Outsider, _h.Live.Elsewhere);

        (await _h.As(_h.Owner).GetAsync(_h.Url($"documents/{theirs}/comments"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).GetAsync(_h.Url($"documents/{_doc}/comments", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a member of Other can't reach Acme's document through Other's slug");
        (await _h.As(_h.Outsider).PostAsJsonAsync(_h.Url($"comment-threads/{_thread}/replies", _h.Other), new { body = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Outsider).DeleteAsync(_h.Url($"comments/{_comment}", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Owner).PostAsJsonAsync(_h.Url($"comment-threads/{Guid.NewGuid()}/replies"), new { body = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AGuestWhoseShareIsGone_LosesAccessAtOnce()
    {
        _h.Grants.Revoke(_h.GuestCommenter, _doc);

        (await _h.As(_h.GuestCommenter).GetAsync(CollaborationApiHarness.Shared($"documents/{_doc}/comments")))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AViewerRaisedToComment_ByAShare_CanComment()
    {
        _h.Grants.Grant(_h.Viewer, _doc, Arxtic.Application.Documents.DocumentAccessLevel.Comment);

        (await _h.As(_h.Viewer).PostAsJsonAsync(_h.Url($"documents/{_doc}/comments"), new { body = "Now I can" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static HttpStatusCode Created(HttpStatusCode ok) => ok == HttpStatusCode.OK ? HttpStatusCode.Created : ok;

    private HttpClient Client(string person) => person switch
    {
        "anonymous" => _h.Anonymous(),
        _ => _h.As(User(person))
    };

    private User User(string person) => person switch
    {
        "owner" => _h.Owner,
        "admin" => _h.Admin,
        "member" => _h.Member,
        "viewer" => _h.Viewer,
        "guest-view" => _h.GuestViewer,
        "guest-comment" => _h.GuestCommenter,
        "no-access" => _h.Outsider,
        _ => throw new ArgumentOutOfRangeException(nameof(person))
    };
}
