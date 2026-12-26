using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// The document routes (CONTRACTS C12) with several signed-in users and everything in memory, the collab service
/// faked: Members and above create, change, trash, restore and delete; Viewers only read and get view tokens; a
/// document of another workspace is not found, whichever slug is used.
/// </summary>
public sealed class DocumentsApiTests : IAsyncLifetime
{
    private const string TokenSecret = "collab-token-secret-for-tests-0123456789";

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly FakeCollabClient _collab = new();
    private readonly User _owner = new("user|olivia", "Olivia", "olivia@example.com");
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Workspace _other = null!;
    private Project _roadmap = null!;
    private Project _research = null!;
    private Project _otherProject = null!;

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _factory = Factory(new() { ["Collab:TokenSecret"] = TokenSecret });
        _factory.Users.Users.AddRange([_owner, _member, _viewer, _outsider]);
        _acme = _factory.Workspaces.AddTeam("Acme", _owner.Id);
        _factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _other = _factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _owner.Id);
        _research = new Project("Research", _acme.Id, _owner.Id);
        _otherProject = new Project("Elsewhere", _other.Id, _outsider.Id);
        _projects.Projects.AddRange([_roadmap, _research, _otherProject]);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AMember_CreatesADocument_ThroughTheCollabService()
    {
        var response = await As(_member).PostAsJsonAsync(Url(), new
        {
            projectId = _roadmap.Id,
            title = "  Competitor brief ",
            content = new { markdown = "# Pricing\n\nStarter is $12" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = document.GetProperty("id").GetGuid();
        response.Headers.Location!.ToString().Should().Be($"/api/workspaces/{_acme.Slug}/documents/{id}");
        document.GetProperty("title").GetString().Should().Be("Competitor brief");
        document.GetProperty("projectId").GetGuid().Should().Be(_roadmap.Id);
        document.GetProperty("access").GetString().Should().Be("Edit");
        document.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Max");
        document.GetProperty("lastEditedBy").GetProperty("id").GetGuid().Should().Be(_member.Id);
        document.GetProperty("brief").ValueKind.Should().Be(JsonValueKind.Null);
        document.GetProperty("deletedAt").ValueKind.Should().Be(JsonValueKind.Null);
        document.GetProperty("templateKey").ValueKind.Should().Be(JsonValueKind.Null);
        document.GetProperty("liveSectionCount").GetInt32().Should().Be(0);
        document.GetProperty("changesWaiting").GetInt32().Should().Be(0);
        document.GetProperty("staleSections").GetInt32().Should().Be(0);

        _collab.Calls.Should().Equal($"create {id} Created");
        _collab.Created[id]!.Markdown.Should().Be("# Pricing\n\nStarter is $12");
        _documents.Documents.Should().ContainSingle(d => d.Id == id && d.WorkspaceId == _acme.Id);
    }

    [Fact]
    public async Task Create_WithoutContent_AsksForAnEmptyDocument()
    {
        var id = await CreateAsync(_owner, "Empty");

        _collab.Created[id].Should().BeNull();
    }

    [Fact]
    public async Task Create_WhenTheCollabServiceIsDown_Is502_AndLeavesNoDocument()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");

        var response = await As(_member).PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = "Doomed" });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("collab-unavailable");
        problem.GetProperty("detail").GetString().Should().Contain("can't be reached");
        _documents.Documents.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CollabErrorKind.InvalidRequest, 422, HttpStatusCode.UnprocessableEntity, "invalid-content")]
    [InlineData(CollabErrorKind.Conflict, 409, HttpStatusCode.Conflict, "document-conflict")]
    [InlineData(CollabErrorKind.NotFound, 404, HttpStatusCode.BadGateway, "collab-unavailable")]
    public async Task Create_WhenTheCollabServiceRefuses_IsAProblem_AndLeavesNoDocument(
        CollabErrorKind kind, int collabStatus, HttpStatusCode expected, string type)
    {
        _collab.Failure = new CollabRequestException(kind, collabStatus, "Markdown nests too deeply");

        var response = await As(_member).PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = "Deep", content = new { markdown = "> > >" } });

        response.StatusCode.Should().Be(expected);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be(type);
        if (kind == CollabErrorKind.InvalidRequest)
            problem.GetProperty("detail").GetString().Should().Contain("Markdown nests too deeply");
        _documents.Documents.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_RefusesBadInput()
    {
        var client = As(_member);

        (await client.PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = " " }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = new string('x', 201) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = "T", content = new { templateKey = "battlecard" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "templates come with live sections");
        (await client.PostAsJsonAsync(Url(), new { projectId = Guid.NewGuid(), title = "T" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(Url(), new { projectId = _otherProject.Id, title = "T" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "the project is in another workspace");
        _collab.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AViewer_Reads_ButCantChangeAnything()
    {
        var id = await CreateAsync(_owner, "Brief");
        var viewer = As(_viewer);

        (await viewer.GetFromJsonAsync<JsonElement>(Url())).GetArrayLength().Should().Be(1);
        (await viewer.GetFromJsonAsync<JsonElement>(Url(id))).GetProperty("access").GetString().Should().Be("View");
        (await viewer.PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PutAsJsonAsync(Url(id), new { title = "Renamed" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.DeleteAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync(Url(id, "/restore-from-trash"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.DeleteAsync(Url(id) + "?permanent=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var token = await viewer.PostAsync(Url(id, "/collab-token"), null);
        token.StatusCode.Should().Be(HttpStatusCode.OK);
        Claims(await token.Content.ReadFromJsonAsync<JsonElement>())["acc"].Should().Be("view");
        _documents.Documents.Single().Title.Should().Be("Brief");
    }

    [Fact]
    public async Task ADocumentOfAnotherWorkspace_IsNotFound_WhicheverSlugIsUsed()
    {
        var id = await CreateAsync(_owner, "Secret plan");
        var outsider = As(_outsider);

        // Not a member of acme.
        (await outsider.GetAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetAsync(Url())).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Through their own workspace: the document isn't there.
        foreach (var response in new[]
                 {
                     await outsider.GetAsync(Url(id, slug: _other.Slug)),
                     await outsider.PutAsJsonAsync(Url(id, slug: _other.Slug), new { title = "Mine now" }),
                     await outsider.DeleteAsync(Url(id, slug: _other.Slug)),
                     await outsider.PostAsync(Url(id, "/restore-from-trash", _other.Slug), null),
                     await outsider.PostAsync(Url(id, "/collab-token", _other.Slug), null)
                 })
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetFromJsonAsync<JsonElement>(Url(slug: _other.Slug))).GetArrayLength().Should().Be(0);
        (await outsider.GetFromJsonAsync<JsonElement>(Url(slug: _other.Slug) + $"?projectId={_roadmap.Id}")).GetArrayLength().Should().Be(0);

        // Nor can a member move a document into another workspace's project.
        (await As(_owner).PutAsJsonAsync(Url(id), new { projectId = _otherProject.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var document = _documents.Documents.Single();
        document.Title.Should().Be("Secret plan");
        document.ProjectId.Should().Be(_roadmap.Id);
        document.IsTrashed.Should().BeFalse();
        (await outsider.GetAsync(Url(Guid.NewGuid(), slug: _other.Slug))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Update_ChangesTitleBriefAndProject()
    {
        var id = await CreateAsync(_member, "Draft");
        var client = As(_member);

        var updated = await (await client.PutAsJsonAsync(Url(id), new { title = "Final", brief = " For the sales team ", projectId = _research.Id }))
            .Content.ReadFromJsonAsync<JsonElement>();
        updated.GetProperty("title").GetString().Should().Be("Final");
        updated.GetProperty("brief").GetString().Should().Be("For the sales team");
        updated.GetProperty("projectId").GetGuid().Should().Be(_research.Id);

        var cleared = await (await client.PutAsJsonAsync(Url(id), new { brief = "" })).Content.ReadFromJsonAsync<JsonElement>();
        cleared.GetProperty("brief").ValueKind.Should().Be(JsonValueKind.Null);
        cleared.GetProperty("title").GetString().Should().Be("Final", "omitted fields stay");

        (await client.PutAsJsonAsync(Url(id), new { title = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync(Url(id), new { brief = new string('b', 2001) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync(Url(Guid.NewGuid()), new { title = "X" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Update_OfWhatSomebodyElseChanged_IsRefused()
    {
        var id = await CreateAsync(_member, "Draft");
        var client = As(_member);
        async Task<(HttpStatusCode, string?)> Put(object body)
        {
            var response = await client.PutAsJsonAsync(Url(id), body);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (response.StatusCode == HttpStatusCode.Conflict)
                json.GetProperty("type").GetString().Should().Be("document-changed");
            return (response.StatusCode, json.TryGetProperty("current", out var current) ? current.GetString() : null);
        }

        (await Put(new { brief = "Ada's", previousBrief = "" })).Should().Be((HttpStatusCode.OK, null));
        (await Put(new { brief = "Bob's", previousBrief = "" })).Should().Be((HttpStatusCode.Conflict, "Ada's"));
        (await Put(new { title = "Final", previousTitle = "Draft" })).Should().Be((HttpStatusCode.OK, null));
        (await Put(new { title = "Last", previousTitle = "Draft" })).Should().Be((HttpStatusCode.Conflict, "Final"));

        var document = await client.GetFromJsonAsync<JsonElement>(Url(id));
        document.GetProperty("brief").GetString().Should().Be("Ada's");
        document.GetProperty("title").GetString().Should().Be("Final");
    }

    [Fact]
    public async Task Trash_HidesTheDocument_MakesItReadOnly_AndRestoreBringsItBack()
    {
        var id = await CreateAsync(_member, "Notes");
        var keep = await CreateAsync(_member, "Keep");
        var client = As(_member);

        (await client.DeleteAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.NoContent, "trashing twice is a no-op");
        _collab.Calls.Should().ContainSingle(c => c == $"disconnect {id}");

        Ids(await client.GetFromJsonAsync<JsonElement>(Url())).Should().Equal(keep);
        var trash = await client.GetFromJsonAsync<JsonElement>(Url() + "?deleted=true");
        Ids(trash).Should().Equal(id);
        trash[0].GetProperty("deletedAt").ValueKind.Should().Be(JsonValueKind.String);

        var trashed = await client.GetFromJsonAsync<JsonElement>(Url(id));
        trashed.GetProperty("access").GetString().Should().Be("View");
        (await client.PutAsJsonAsync(Url(id), new { title = "Edited" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var viewToken = Claims(await (await client.PostAsync(Url(id, "/collab-token"), null)).Content.ReadFromJsonAsync<JsonElement>());
        viewToken["acc"].Should().Be("view", "a document in the trash is read-only");
        // The disconnect refuses tokens issued before the trash, in milliseconds on this server's clock; one issued
        // after it, even in the same second, is newer (CONTRACTS C7).
        var trashedAt = _collab.IssuedBefore.Single();
        trashedAt.Should().NotBeNull();
        long.Parse(viewToken["iat_ms"]).Should().BeGreaterThanOrEqualTo(trashedAt!.Value.ToUnixTimeMilliseconds());

        var restored = await client.PostAsync(Url(id, "/restore-from-trash"), null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await restored.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("deletedAt").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("access").GetString().Should().Be("Edit");
        _collab.Calls.Count(c => c == $"disconnect {id}").Should().Be(2, "editors reconnect after restore too");
        Ids(await client.GetFromJsonAsync<JsonElement>(Url())).Should().BeEquivalentTo([id, keep]);
        (await client.PostAsync(Url(id, "/restore-from-trash"), null)).StatusCode.Should().Be(HttpStatusCode.OK, "restoring twice is a no-op");
    }

    [Fact]
    public async Task Trash_StillWorks_WhenTheCollabServiceIsDown()
    {
        var id = await CreateAsync(_member, "Notes");
        _collab.Failure = new CollabUnavailableException("down");

        (await As(_member).DeleteAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _documents.Documents.Single().IsTrashed.Should().BeTrue();
    }

    [Fact]
    public async Task PermanentDelete_NeedsTheTrashFirst_ThenRemovesEverything()
    {
        var id = await CreateAsync(_member, "Old");
        var client = As(_member);

        var refused = await client.DeleteAsync(Url(id) + "?permanent=true");
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _documents.Documents.Should().ContainSingle();

        (await client.DeleteAsync(Url(id))).EnsureSuccessStatusCode();
        (await client.DeleteAsync(Url(id) + "?permanent=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _collab.Calls.Should().Contain($"delete {id}");
        _documents.Documents.Should().BeEmpty();
        _documents.Projections.Should().NotContainKey(id);
        (await client.GetAsync(Url(id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_FiltersByProjectTitleAndTrash_NewestFirst()
    {
        var a = await CreateAsync(_member, "Pricing brief");
        var b = await CreateAsync(_member, "Release notes", _research.Id);
        var c = await CreateAsync(_member, "pricing FAQ");
        var client = As(_member);

        Ids(await client.GetFromJsonAsync<JsonElement>(Url())).Should().Equal(c, b, a);
        Ids(await client.GetFromJsonAsync<JsonElement>(Url() + $"?projectId={_research.Id}")).Should().Equal(b);
        Ids(await client.GetFromJsonAsync<JsonElement>(Url() + "?q=PRICING")).Should().Equal(c, a);
        Ids(await client.GetFromJsonAsync<JsonElement>(Url() + "?deleted=true")).Should().BeEmpty();

        var summary = (await client.GetFromJsonAsync<JsonElement>(Url()))[0];
        summary.TryGetProperty("brief", out _).Should().BeFalse("a summary is the C12 DocumentSummary");
        summary.GetProperty("lastEditedBy").GetProperty("name").GetString().Should().Be("Max");
    }

    [Fact]
    public async Task List_CountsLiveSections_FromTheProjection()
    {
        var id = await CreateAsync(_member, "Watch");
        _documents.Projections[id] = (FakeCollabClient.ProjectionOf("x", Guid.NewGuid(), Guid.NewGuid()), DateTime.UtcNow.AddMinutes(1));

        var summary = (await As(_member).GetFromJsonAsync<JsonElement>(Url()))[0];

        summary.GetProperty("liveSectionCount").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task List_PutsTheMostRecentlyEditedFirst_NotTheMostRecentlyRenamed()
    {
        var a = await CreateAsync(_member, "A");
        var b = await CreateAsync(_member, "B");
        var c = await CreateAsync(_member, "C");
        var client = As(_member);

        (await client.PutAsJsonAsync(Url(a), new { title = "A renamed" })).EnsureSuccessStatusCode();
        Ids(await client.GetFromJsonAsync<JsonElement>(Url())).Should().Equal(c, b, a);

        // An edit (as the collab service records it) moves the document up.
        _documents.Documents.Single(d => d.Id == a).MarkEdited(_owner.Id);
        var list = await client.GetFromJsonAsync<JsonElement>(Url());
        Ids(list).Should().Equal(a, c, b);
        list[0].GetProperty("lastEditedBy").GetProperty("name").GetString().Should().Be("Olivia");
    }

    [Fact]
    public async Task CollabToken_FollowsC6()
    {
        var id = await CreateAsync(_member, "Live");

        var response = await As(_member).PostAsync(Url(id, "/collab-token"), null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("url").GetString().Should().Be("/collab");
        body.GetProperty("documentName").GetString().Should().Be($"doc:{id}");
        var claims = Claims(body);
        claims["sub"].Should().Be(_member.Id.ToString());
        claims["doc"].Should().Be(id.ToString());
        claims["ws"].Should().Be(_acme.Id.ToString());
        claims["acc"].Should().Be("edit");
        claims["name"].Should().Be("Max");
        claims["color"].Should().MatchRegex("^#[0-9a-f]{6}$");
        body.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(15), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CollabToken_WithoutATokenSecret_Is502()
    {
        await using var factory = Factory(new());
        factory.Users.Users.Add(_member);
        var team = factory.Workspaces.AddTeam("Acme", _member.Id);
        var document = new Document(team.Id, _roadmap.Id, "Doc", _member.Id);
        _documents.Documents.Add(document);

        var response = await OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"))
            .PostAsync($"/api/workspaces/{team.Slug}/documents/{document.Id}/collab-token", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("collab-unavailable");
    }

    private ArxticApiFactory Factory(Dictionary<string, string?> settings) =>
        new(
            settings,
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<Arxtic.Domain.Documents.IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentFileRepository>(new InMemoryDocumentFileRepository());
                services.AddSingleton<ICollabClient>(_collab);
                services.AddInMemoryLiveSections();
            });

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string Url(Guid? id = null, string suffix = "", string? slug = null) =>
        $"/api/workspaces/{slug ?? _acme.Slug}/documents" + (id is null ? "" : $"/{id}") + suffix;

    private async Task<Guid> CreateAsync(User user, string title, Guid? projectId = null)
    {
        var response = await As(user).PostAsJsonAsync(Url(), new { projectId = projectId ?? _roadmap.Id, title });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await Task.Delay(5); // distinct timestamps, for ordering
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static List<Guid> Ids(JsonElement list) => list.EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToList();

    /// <summary>Validates the token as the collab service would and returns its claims.</summary>
    private static Dictionary<string, string> Claims(JsonElement tokenResponse)
    {
        var result = new JsonWebTokenHandler().ValidateTokenAsync(tokenResponse.GetProperty("token").GetString(), new TokenValidationParameters
        {
            ValidIssuer = "arxtic-api",
            ValidAudience = "arxtic-collab",
            IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(TokenSecret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
        }).GetAwaiter().GetResult();
        result.IsValid.Should().BeTrue(result.Exception?.Message);
        return result.Claims.ToDictionary(c => c.Key, c => c.Value.ToString()!);
    }
}
