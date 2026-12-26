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
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// A person's starred and recent documents (CONTRACTS C12.1): any member stars and opens what they can read, Viewers
/// included; each person sees only their own; documents in the trash leave both lists; an outsider finds nothing.
/// </summary>
public sealed class PersonalDocumentsApiTests : IAsyncLifetime
{
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryPersonalDocumentRepository _personal;
    private readonly FakeCollabClient _collab = new();
    private readonly User _owner = new("user|olivia", "Olivia", "olivia@example.com");
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Workspace _other = null!;
    private Project _roadmap = null!;

    public PersonalDocumentsApiTests() => _personal = new InMemoryPersonalDocumentRepository(_documents);

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _factory = new ArxticApiFactory([], services =>
        {
            services.AddSingleton<IProjectRepository>(_projects);
            services.AddSingleton<IDocumentRepository>(_documents);
            services.AddSingleton<IPersonalDocumentRepository>(_personal);
            services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
            services.AddSingleton<IDocumentFileRepository>(new InMemoryDocumentFileRepository());
            services.AddSingleton<ICollabClient>(_collab);
            services.AddInMemoryLiveSections();
        });
        _factory.Users.Users.AddRange([_owner, _member, _viewer, _outsider]);
        _acme = _factory.Workspaces.AddTeam("Acme", _owner.Id);
        _factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _other = _factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _owner.Id);
        _projects.Projects.AddRange([_roadmap, new Project("Elsewhere", _other.Id, _outsider.Id)]);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AMember_StarsDocuments_TheLatestStarFirst_AndStarringAgainKeepsTheFirstStar()
    {
        var brief = await CreateAsync("Brief");
        var plan = await CreateAsync("Plan");
        var client = As(_member);

        var first = await client.PutAsync(Url(brief, "/star"), null);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var star = await first.Content.ReadFromJsonAsync<JsonElement>();
        star.GetProperty("documentId").GetGuid().Should().Be(brief);
        await Task.Delay(5);
        (await client.PutAsync(Url(plan, "/star"), null)).EnsureSuccessStatusCode();
        var again = await (await client.PutAsync(Url(brief, "/star"), null)).Content.ReadFromJsonAsync<JsonElement>();

        again.GetProperty("starredAt").GetDateTime().Should().Be(star.GetProperty("starredAt").GetDateTime());
        var starred = await client.GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"));
        Ids(starred).Should().Equal(plan, brief);
        starred[0].GetProperty("title").GetString().Should().Be("Plan");

        (await client.DeleteAsync(Url(plan, "/star"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(Url(plan, "/star"))).StatusCode.Should().Be(HttpStatusCode.NoContent, "unstarring is idempotent");
        Ids(await client.GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"))).Should().Equal(brief);
    }

    [Fact]
    public async Task Stars_AreEachPersonsOwn_AndAViewerStarsToo()
    {
        var brief = await CreateAsync("Brief");

        (await As(_viewer).PutAsync(Url(brief, "/star"), null)).StatusCode.Should().Be(HttpStatusCode.OK);

        Ids(await As(_viewer).GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"))).Should().Equal(brief);
        Ids(await As(_member).GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"))).Should().BeEmpty();
    }

    [Fact]
    public async Task AnOutsider_FindsNeitherTheDocumentNorTheLists()
    {
        var brief = await CreateAsync("Brief");
        var outsider = As(_outsider);

        (await outsider.PutAsync(Url(brief, "/star"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.PutAsync(Url(brief, "/star", _other.Slug), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.PostAsync(Url(brief, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetAsync(Url(suffix: "/starred"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetAsync(Url(suffix: "/recent"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _personal.Stars.Should().BeEmpty();
        _personal.Visits.Should().BeEmpty();
    }

    [Fact]
    public async Task ADocumentInTheTrash_LeavesBothLists_CantBeStarred_AndComesBackWhenRestored()
    {
        var brief = await CreateAsync("Brief");
        var client = As(_member);
        (await client.PutAsync(Url(brief, "/star"), null)).EnsureSuccessStatusCode();
        (await client.PostAsync(Url(brief, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.DeleteAsync(Url(brief))).EnsureSuccessStatusCode();

        Ids(await client.GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"))).Should().BeEmpty();
        Ids(await client.GetFromJsonAsync<JsonElement>(Url(suffix: "/recent"))).Should().BeEmpty();
        (await client.PutAsync(Url(brief, "/star"), null)).StatusCode.Should().Be(HttpStatusCode.OK, "it was starred before");
        (await client.DeleteAsync(Url(brief, "/star"))).EnsureSuccessStatusCode();
        var refused = await client.PutAsync(Url(brief, "/star"), null);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsync(Url(brief, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PostAsync(Url(brief, "/restore-from-trash"), null)).EnsureSuccessStatusCode();
        Ids(await client.GetFromJsonAsync<JsonElement>(Url(suffix: "/recent"))).Should().Equal([brief], "the visit before the trash counts");
    }

    [Fact]
    public async Task RecentDocuments_AreTheCallersOwnVisits_TheLatestFirst()
    {
        var brief = await CreateAsync("Brief");
        var plan = await CreateAsync("Plan");
        var notes = await CreateAsync("Notes");
        foreach (var id in new[] { brief, plan, notes, brief })
        {
            (await As(_member).PostAsync(Url(id, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            await Task.Delay(5);
        }
        (await As(_viewer).PostAsync(Url(plan, "/visits"), null)).EnsureSuccessStatusCode();

        Ids(await As(_member).GetFromJsonAsync<JsonElement>(Url(suffix: "/recent"))).Should().Equal(brief, notes, plan);
        Ids(await As(_member).GetFromJsonAsync<JsonElement>(Url(suffix: "/recent?limit=2"))).Should().Equal(brief, notes);
        Ids(await As(_viewer).GetFromJsonAsync<JsonElement>(Url(suffix: "/recent"))).Should().Equal(plan);
        (await As(_member).GetAsync(Url(suffix: "/recent?limit=0"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).GetAsync(Url(suffix: "/recent?limit=51"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task APerson_StarsAtMostTwoHundredDocumentsInAWorkspace()
    {
        var now = DateTime.UtcNow;
        for (var i = 0; i < DocumentStar.MaxPerWorkspace; i++)
        {
            var document = new Document(_acme.Id, _roadmap.Id, $"Doc {i}", _owner.Id);
            _documents.Documents.Add(document);
            _personal.Stars.Add(new DocumentStar(_member.Id, document.Id, _acme.Id, now.AddSeconds(-i)));
        }
        var brief = await CreateAsync("Brief");

        var refused = await As(_member).PutAsync(Url(brief, "/star"), null);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("200");
        (await As(_owner).PutAsync(Url(brief, "/star"), null)).StatusCode.Should().Be(HttpStatusCode.OK, "the limit is each person's");
    }

    [Fact]
    public async Task VisitsBeyondTheLatestHundred_AreDropped()
    {
        var start = DateTime.UtcNow.AddHours(-1);
        for (var i = 0; i < DocumentVisit.KeptPerWorkspace + 5; i++)
            await _personal.RecordVisitAsync(new DocumentVisit(_member.Id, Guid.NewGuid(), _acme.Id, start.AddSeconds(i)));

        _personal.Visits.Should().HaveCount(DocumentVisit.KeptPerWorkspace);
        _personal.Visits.Min(v => v.VisitedAt).Should().Be(start.AddSeconds(5));
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string Url(Guid? id = null, string suffix = "", string? slug = null) =>
        $"/api/workspaces/{slug ?? _acme.Slug}/documents" + (id is null ? "" : $"/{id}") + suffix;

    private async Task<Guid> CreateAsync(string title)
    {
        var response = await As(_member).PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static List<Guid> Ids(JsonElement list) => list.EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToList();
}
