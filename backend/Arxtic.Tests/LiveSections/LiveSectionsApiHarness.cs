using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The API in memory for live section tests: a team (Owner, Member, Viewer) and another workspace, a project in
/// each, documents and sources in memory, and <see cref="LiveCollabClient"/> as the collab service.
/// </summary>
public sealed class LiveSectionsApiHarness : IAsyncDisposable
{
    public InMemoryProjectRepository Projects { get; } = new();
    public InMemoryDocumentRepository Documents { get; }
    public InMemorySourceRepository Sources { get; } = new();
    public InMemorySourceSnapshotRepository Snapshots { get; } = new();
    public LiveCollabClient Collab { get; } = new();
    public LiveSectionStore Store { get; } = new();
    public InMemoryJobRepository Jobs { get; } = new();
    public InMemorySectionRunRepository Runs { get; } = new();
    public InMemorySectionDeletionLedgerRepository Ledgers { get; } = new();
    public InMemoryDocumentDeletionLedgerRepository DocumentLedgers { get; } = new();
    public InMemoryNotificationRepository Notifications { get; } = new();

    public User Owner { get; } = new("user|olivia", "Olivia", "olivia@example.com");
    public User Member { get; } = new("user|max", "Max", "max@example.com");
    public User Viewer { get; } = new("user|vera", "Vera", "vera@example.com");
    public User Outsider { get; } = new("user|otto", "Otto", "otto@example.com");

    public ArxticApiFactory Factory { get; }
    public Workspace Acme { get; }
    public Workspace Other { get; }
    public Project Roadmap { get; }
    public Project Elsewhere { get; }

    /// <param name="settings">Extra settings (AI, limits), added to the OIDC test settings.</param>
    /// <param name="documents">The documents in memory, when the caller shares them with its own fakes.</param>
    public LiveSectionsApiHarness(
        Dictionary<string, string?>? settings = null, Action<IServiceCollection>? more = null, InMemoryDocumentRepository? documents = null)
    {
        Documents = documents ?? new InMemoryDocumentRepository();
        Collab.Documents = Documents;
        Collab.AppliedChanges = Store.AppliedChanges;
        Store.Documents = Documents;
        Store.Sources = Sources;
        Store.Projects = Projects;

        Factory = new ArxticApiFactory(
            settings ?? [],
            services =>
            {
                services.AddSingleton<IProjectRepository>(Projects);
                services.AddSingleton<IDocumentRepository>(Documents);
                services.AddSingleton<Arxtic.Domain.Documents.IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentFileRepository>(new InMemoryDocumentFileRepository());
                services.AddSingleton<ISourceRepository>(Sources);
                services.AddSingleton<ISourceSnapshotRepository>(Snapshots);
                services.AddSingleton<ICollabClient>(Collab);
                services.AddInMemoryLiveSections(Store, Jobs, Runs, Notifications, Ledgers, DocumentLedgers);
                more?.Invoke(services);
            });
        Factory.Users.Users.AddRange([Owner, Member, Viewer, Outsider]);
        Acme = Factory.Workspaces.AddTeam("Acme", Owner.Id);
        Factory.Workspaces.AddMember(Acme, Member, WorkspaceRole.Member);
        Factory.Workspaces.AddMember(Acme, Viewer, WorkspaceRole.Viewer);
        Other = Factory.Workspaces.AddTeam("Other", Outsider.Id);
        Roadmap = new Project("Roadmap", Acme.Id, Owner.Id);
        Elsewhere = new Project("Elsewhere", Other.Id, Outsider.Id);
        Projects.Projects.AddRange([Roadmap, Elsewhere]);
    }

    /// <summary>A setting that turns AI on (an OpenAI-compatible server nobody calls).</summary>
    public static Dictionary<string, string?> WithAi(Dictionary<string, string?>? more = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Ai:Provider"] = "openai",
            ["Ai:BaseUrl"] = "http://127.0.0.1:1/v1",
            ["Ai:Model"] = "test-model"
        };
        foreach (var (key, value) in more ?? [])
            settings[key] = value;
        return settings;
    }

    public HttpClient As(User user) => OidcTestTokens.Client(Factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    public string Url(string path, Workspace? workspace = null) => $"/api/workspaces/{(workspace ?? Acme).Slug}/{path}";

    /// <summary>A document whose lines become one block each, created through the API.</summary>
    public async Task<Guid> CreateDocumentAsync(string markdown = "# Pricing\nStarter is $12\nPro is $30", User? as_ = null, Project? project = null)
    {
        var response = await As(as_ ?? Member).PostAsJsonAsync(Url("documents", project == Elsewhere ? Other : Acme),
            new { projectId = (project ?? Roadmap).Id, title = "Competitor brief", content = new { markdown } });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    public Source AddSource(string name = "Pricing page", Project? project = null)
    {
        var source = new Source((project ?? Roadmap).Id, ConnectorType.WebPage, name, """{"url":"https://example.com/pricing"}""");
        Sources.Sources.Add(source);
        return source;
    }

    /// <summary>Creates a section through the API and returns its JSON.</summary>
    public async Task<JsonElement> CreateSectionAsync(Guid documentId, object body, User? as_ = null)
    {
        var response = await As(as_ ?? Member).PostAsJsonAsync(Url($"documents/{documentId}/sections"), body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}
