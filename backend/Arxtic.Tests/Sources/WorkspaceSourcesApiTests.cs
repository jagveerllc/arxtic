using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>
/// <c>GET /api/workspaces/{slug}/sources</c>: the Sources page in one request. Every source of the workspace's
/// projects (archived ones too) with its project, most recently changed first, for any member; nothing of another
/// workspace.
/// </summary>
public sealed class WorkspaceSourcesApiTests : IAsyncLifetime
{
    private static readonly DateTime Monday = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly LiveSectionStore _sections = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Workspace _other = null!;

    public Task InitializeAsync()
    {
        _factory = new ArxticApiFactory(
            new Dictionary<string, string?>(),
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(_snapshots);
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddInMemoryLiveSections(_sections);
            });
        _factory.Users.Users.AddRange([_member, _viewer, _outsider]);
        _acme = _factory.Workspaces.AddTeam("Acme", _member.Id);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _other = _factory.Workspaces.AddTeam("Other", _outsider.Id);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task OneSource_ShowsHowWhatWasLastReadStarts()
    {
        var pricing = Source(Project(_acme, "Roadmap"), "Pricing");
        var url = $"/api/workspaces/{_acme.Slug}/projects/{pricing.ProjectId}/sources/{pricing.Id}";
        (await ReadAsync()).ValueKind.Should().Be(JsonValueKind.Null, "nothing was read yet");

        _snapshots.Snapshots.Add(SourceSnapshot.Succeeded(pricing.Id, Monday, "Team costs $15." + new string('x', 1000), "hash", null, [], null, null));
        (await ReadAsync()).GetString().Should().StartWith("Team costs $15.").And.HaveLength(400);

        async Task<JsonElement> ReadAsync() =>
            (await Client(_viewer).GetFromJsonAsync<JsonElement>(url)).GetProperty("preview");
    }

    [Fact]
    public async Task OneSource_NamesTheSectionsThatReadIt()
    {
        var roadmap = Project(_acme, "Roadmap");
        var pricing = Source(roadmap, "Pricing");
        var document = new Document(_acme.Id, roadmap.Id, "Competitor brief", _member.Id);
        _documents.Documents.Add(document);
        LiveSection Reads(string title, Source source)
        {
            var section = new LiveSection(document.Id, _acme.Id, title, "Keep it current.", LiveSectionMode.Watch, ChangesMode.AskFirst,
                SectionRhythm.OnChange(), AddPosition.Top, _member.Id, Monday, Monday);
            section.SetInputs([new SectionInputSpec(SectionInputKind.Source, source.Id)], Monday);
            _sections.Sections.Add(section);
            return section;
        }
        var prices = Reads("Prices", pricing);
        Reads("News", Source(roadmap, "Changelog"));

        var source = await Client(_viewer).GetFromJsonAsync<JsonElement>(
            $"/api/workspaces/{_acme.Slug}/projects/{roadmap.Id}/sources/{pricing.Id}");

        var reader = source.GetProperty("readBy").EnumerateArray().Should().ContainSingle().Subject;
        (reader.GetProperty("document").GetProperty("title").GetString(), reader.GetProperty("section").GetProperty("id").GetGuid(),
            reader.GetProperty("section").GetProperty("title").GetString()).Should().Be(("Competitor brief", prices.Id, "Prices"));
    }

    [Fact]
    public async Task EverySourceOfTheWorkspacesProjects_ArchivedOnesToo_WithItsProject_MostRecentlyChangedFirst()
    {
        var roadmap = Project(_acme, "Roadmap");
        var old = Project(_acme, "Old plans");
        old.Archive();
        var theirs = Project(_other, "Theirs");
        var pricing = Source(roadmap, "Pricing", changedAt: Monday);
        var changelog = Source(old, "Changelog", changedAt: Monday.AddDays(1));
        var beta = Source(roadmap, "beta notes");
        var alpha = Source(roadmap, "Alpha notes");
        Source(theirs, "Their feed", changedAt: Monday.AddDays(2));

        var rows = await List(_member);

        rows.Select(r => r.GetProperty("source").GetProperty("id").GetGuid())
            .Should().Equal(changelog.Id, pricing.Id, alpha.Id, beta.Id);
        var first = rows[0];
        first.GetProperty("source").GetProperty("projectId").GetGuid().Should().Be(old.Id);
        first.GetProperty("source").GetProperty("connectorType").GetString().Should().Be("WebPage");
        first.GetProperty("project").GetProperty("id").GetGuid().Should().Be(old.Id);
        first.GetProperty("project").GetProperty("name").GetString().Should().Be("Old plans");
        first.GetProperty("project").GetProperty("archivedAt").ValueKind.Should().Be(JsonValueKind.String);
        rows[1].GetProperty("project").GetProperty("archivedAt").ValueKind.Should().Be(JsonValueKind.Null);

        (await List(_viewer)).Should().HaveCount(4, "Viewers read the workspace's sources too");
    }

    [Fact]
    public async Task AWorkspaceWithoutProjectsOrSources_IsAnEmptyList()
    {
        (await List(_member)).Should().BeEmpty();
        Project(_acme, "Roadmap");
        (await List(_member)).Should().BeEmpty();
    }

    [Fact]
    public async Task SomeoneOutsideTheWorkspace_GetsNotFound()
    {
        Source(Project(_acme, "Roadmap"), "Pricing");

        var response = await Client(_outsider).GetAsync($"/api/workspaces/{_acme.Slug}/sources");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private Project Project(Workspace workspace, string name)
    {
        var project = new Project(name, workspace.Id, _member.Id);
        _projects.Projects.Add(project);
        return project;
    }

    private Source Source(Project project, string name, DateTime? changedAt = null)
    {
        var source = new Source(project.Id, ConnectorType.WebPage, name, """{"url":"https://acme.example/pricing"}""");
        if (changedAt is { } at)
            source.RecordCheck(at, error: null, changed: true, nextCheckIn: TimeSpan.FromDays(1));
        _sources.Sources.Add(source);
        return source;
    }

    private async Task<List<JsonElement>> List(User user)
    {
        var body = await Client(user).GetFromJsonAsync<JsonElement>($"/api/workspaces/{_acme.Slug}/sources");
        return body.EnumerateArray().ToList();
    }

    private HttpClient Client(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));
}
