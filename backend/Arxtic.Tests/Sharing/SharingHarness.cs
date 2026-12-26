using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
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
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// The API in memory for sharing tests: team Acme with an Owner, an Admin, a Member
/// and two Viewers, people who aren't members (Gus, Gwen, Tess, Uma), another workspace (Other, with Otto), a document
/// in each, and the collab service faked.
/// </summary>
public sealed class SharingHarness : IAsyncDisposable
{
    public const string TokenSecret = "collab-token-secret-for-sharing-tests-0123";

    public InMemoryProjectRepository Projects { get; } = new();
    public InMemoryDocumentRepository Documents { get; } = new();
    public InMemoryDocumentSharingRepository Sharing { get; }
    public InMemorySourceRepository Sources { get; } = new();
    public FakeCollabClient Collab { get; } = new();
    public LiveSectionStore Store { get; } = new();
    public InMemoryDocumentVersionRepository Versions { get; } = new();
    public InMemoryDocumentFileRepository Files { get; } = new();
    public TestClock Clock { get; } = new();

    public User Owner { get; } = new("user|olivia", "Olivia", "olivia@example.com");
    public User Admin { get; } = new("user|ada", "Ada", "ada@example.com");
    public User Member { get; } = new("user|max", "Max", "max@example.com");
    public User Viewer { get; } = new("user|vera", "Vera", "vera@example.com");
    public User Viewer2 { get; } = new("user|vic", "Vic", "vic@example.com");
    public User Gus { get; } = new("user|gus", "Gus", "gus@example.com");
    public User Gwen { get; } = new("user|gwen", "Gwen", "gwen@example.com");
    public User Tess { get; } = new("user|tess", "Tess", "tess@example.com");
    public User Uma { get; } = new("user|uma", "Uma", "uma@example.com");
    public User Outsider { get; } = new("user|otto", "Otto", "otto@example.com");

    public ArxticApiFactory Factory { get; }
    public Workspace Acme { get; }
    public Workspace Other { get; }
    public Project Roadmap { get; }
    public Document Doc { get; }
    public Document Foreign { get; }

    public SharingHarness(Dictionary<string, string?>? settings = null, Action<IServiceCollection>? more = null)
    {
        Sharing = new InMemoryDocumentSharingRepository { Documents = Documents };
        Collab.Store = Documents;
        Collab.VersionStore = Versions;
        Store.Documents = Documents;
        Store.Sources = Sources;
        Store.Projects = Projects;

        var all = new Dictionary<string, string?>
        {
            ["Collab:TokenSecret"] = TokenSecret,
            ["App:PublicUrl"] = "https://arxtic.example.com"
        };
        foreach (var (key, value) in settings ?? [])
            all[key] = value;

        Factory = new ArxticApiFactory(all, services =>
        {
            services.AddSingleton<IProjectRepository>(Projects);
            services.AddSingleton<IDocumentRepository>(Documents);
            services.AddSingleton<IDocumentSharingRepository>(Sharing);
            services.AddSingleton<IDocumentFileRepository>(Files);
            services.AddSingleton<IDocumentVersionRepository>(Versions);
            services.AddSingleton<ISourceRepository>(Sources);
            services.AddSingleton<ICollabClient>(Collab);
            services.AddSingleton<TimeProvider>(Clock);
            services.AddInMemoryLiveSections(Store);
            more?.Invoke(services);
        });

        Factory.Users.Users.AddRange([Owner, Admin, Member, Viewer, Viewer2, Gus, Gwen, Tess, Uma, Outsider]);
        Acme = Factory.Workspaces.AddTeam("Acme", Owner.Id);
        Factory.Workspaces.AddMember(Acme, Admin, WorkspaceRole.Admin);
        Factory.Workspaces.AddMember(Acme, Member, WorkspaceRole.Member);
        Factory.Workspaces.AddMember(Acme, Viewer, WorkspaceRole.Viewer);
        Factory.Workspaces.AddMember(Acme, Viewer2, WorkspaceRole.Viewer);
        Other = Factory.Workspaces.AddTeam("Other", Outsider.Id);
        Roadmap = new Project("Roadmap", Acme.Id, Owner.Id);
        var elsewhere = new Project("Elsewhere", Other.Id, Outsider.Id);
        Projects.Projects.AddRange([Roadmap, elsewhere]);

        Doc = AddDocument(Acme, Roadmap, Owner, "Competitor brief");
        Foreign = AddDocument(Other, elsewhere, Outsider, "Their plan");
    }

    public Document AddDocument(Workspace workspace, Project project, User creator, string title)
    {
        var document = new Document(workspace.Id, project.Id, title, creator.Id);
        Documents.Documents.Add(document);
        Documents.Projections[document.Id] = (FakeCollabClient.ProjectionOf("Starter is $12"), DateTime.UtcNow);
        return document;
    }

    /// <summary>A file stored in its row, uploaded for <paramref name="document"/> (or the workspace when null).</summary>
    public DocumentFile AddFile(Workspace workspace, Document? document, string contentType = "image/png", string name = "chart.png", int size = 4)
    {
        var file = new DocumentFile(workspace.Id, document?.Id, name, contentType, size, Owner.Id);
        var content = new byte[size];
        new byte[] { 0x89, 0x50, 0x4e, 0x47 }.CopyTo(content, 0);
        file.StoreInRow(content);
        Files.Files.Add(file);
        return file;
    }

    /// <summary>A Direct share, written as the API would.</summary>
    public DocumentShare Share(Document document, User user, ShareAccess access, User? by = null)
    {
        var share = DocumentShare.Direct(document, user.Id, access, (by ?? Owner).Id, Clock.GetUtcNow().UtcDateTime);
        Sharing.Shares.Add(share);
        return share;
    }

    /// <summary>The document's Signed link, written as the API would.</summary>
    public DocumentLink Link(Document document, ShareAccess access, User? by = null)
    {
        var link = NewLink.Signed(document, access, null, (by ?? Owner).Id, Clock.GetUtcNow().UtcDateTime);
        Sharing.AddLinkAsync(link).GetAwaiter().GetResult();
        return link;
    }

    /// <summary>A Link share from redeeming <paramref name="link"/>, written as the API would.</summary>
    public DocumentShare Redeemed(DocumentLink link, User user)
    {
        var share = DocumentShare.FromLink(link, user.Id, Clock.GetUtcNow().UtcDateTime);
        Sharing.Shares.Add(share);
        return share;
    }

    /// <summary>Moves the link's expiry, as if it had been set then.</summary>
    public static void ExpireAt(DocumentLink link, DateTime expiresAt) =>
        typeof(DocumentLink).GetProperty(nameof(DocumentLink.ExpiresAt))!.SetValue(link, expiresAt);

    /// <summary>A pending section suggestion and a resolved one on the document, each with a citation of each source.</summary>
    public (Suggestion Pending, Suggestion Resolved) AddSuggestions(Document document, params Source[] cited)
    {
        var citations = cited.Select(s => new SuggestionCitation(s.Id, null, null, s.Name, "Starter is $15", $"https://internal.example/{s.Name}",
            DateTimeOffset.UtcNow, true)).ToList();
        Suggestion Make(bool direct)
        {
            var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), document.WorkspaceId, document.Id, Guid.NewGuid(), Guid.NewGuid(),
                "Pricing", direct ? "Applied" : "Waiting",
                [new SuggestionEditDraft("b0", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], citations)], DateTime.UtcNow);
            suggestion.RecordPatch([0], direct, new HashSet<int> { 0 }, new Dictionary<int, string>(), direct ? [] : ["b0"], DateTime.UtcNow);
            Store.Suggestions.Add(suggestion);
            return suggestion;
        }
        return (Make(direct: false), Make(direct: true));
    }

    public Source AddSource(ConnectorType type, string name)
    {
        var source = new Source(Roadmap.Id, type, name, """{"url":"https://example.com/pricing"}""");
        Sources.Sources.Add(source);
        return source;
    }

    public HttpClient As(User user, string? workspacesJson = "[]", bool emailVerified = false) =>
        OidcTestTokens.Client(Factory, OidcTestTokens.Token(user.Sub, workspacesJson, name: user.Name, emailVerified: emailVerified, email: user.Email));

    public HttpClient Anonymous() => Factory.CreateClient();

    public string Url(string path, Workspace? workspace = null) => $"/api/workspaces/{(workspace ?? Acme).Slug}/{path}";

    /// <summary>Validates a collab token as the collab service would, and returns its claims.</summary>
    public static Dictionary<string, JsonElement> CollabClaims(JsonElement tokenResponse)
    {
        var result = new JsonWebTokenHandler().ValidateTokenAsync(tokenResponse.GetProperty("token").GetString(), new TokenValidationParameters
        {
            ValidIssuer = "arxtic-api",
            ValidAudience = "arxtic-collab",
            IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(TokenSecret)),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
        }).GetAwaiter().GetResult();
        result.IsValid.Should().BeTrue(result.Exception?.Message);
        using var payload = JsonDocument.Parse(Base64UrlEncoder.Decode(tokenResponse.GetProperty("token").GetString()!.Split('.')[1]));
        return payload.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    /// <summary>Who a search for people finds, on a document's <c>share-candidates</c> or a group's <c>candidates</c>.</summary>
    public static async Task<JsonElement> FindAsync(HttpClient client, string url, string q) =>
        await JsonAsync(await client.PostAsJsonAsync(url, new { q }), HttpStatusCode.OK);

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task<string> ProblemTypeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()!;

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

/// <summary>The real clock, unless a test sets <see cref="Now"/>, so a change's time is known to the millisecond.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset? Now { get; set; }

    public override DateTimeOffset GetUtcNow() => Now ?? System.GetUtcNow();

    /// <summary>Freezes the clock just now, at a time with milliseconds that aren't zero.</summary>
    public DateTimeOffset Freeze()
    {
        var now = System.GetUtcNow();
        var frozen = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, 0, TimeSpan.Zero).AddMilliseconds(345);
        Now = frozen;
        return frozen;
    }
}
