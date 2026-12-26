using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Duplicating a document (CONTRACTS C12): Members and above copy the accepted text (the reader view) into its project or
/// another of the workspace, with its brief and template; images of documents become files of the copy; the mentions it
/// holds are settled as told; a failure leaves nothing behind. Live sections: <c>DuplicateLiveSectionsTests</c>.
/// </summary>
public sealed class DuplicateDocumentApiTests : IAsyncLifetime
{
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryDocumentFileRepository _files = new();
    private readonly InMemoryDocumentMentionRepository _mentions = new();
    private readonly InMemoryObjectStore _objects = new();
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
    private Project _elsewhere = null!;

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _factory = Factory([]);
        Seed(_factory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AMember_DuplicatesADocument_IntoItsProject_AsCopyOf_WithItsBrief()
    {
        var original = await CreateAsync("Competitor brief", "# Pricing\nStarter is $12");
        (await As(_member).PutAsJsonAsync(Url(original), new { brief = "Track the competitors' prices." })).EnsureSuccessStatusCode();

        var response = await As(_member).PostAsync(Url(original, "/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var copy = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = copy.GetProperty("id").GetGuid();
        id.Should().NotBe(original);
        response.Headers.Location!.ToString().Should().Be($"/api/workspaces/{_acme.Slug}/documents/{id}");
        copy.GetProperty("title").GetString().Should().Be("Copy of Competitor brief");
        copy.GetProperty("projectId").GetGuid().Should().Be(_roadmap.Id);
        copy.GetProperty("brief").GetString().Should().Be("Track the competitors' prices.");
        copy.GetProperty("access").GetString().Should().Be("Edit");
        copy.GetProperty("createdBy").GetProperty("name").GetString().Should().Be("Max");
        _collab.Calls.Should().Contain($"render-reader {original}").And.Contain($"create {id} Created");
        var text = _collab.Created[id]!.Json!.Value.GetRawText();
        text.Should().Contain("# Pricing").And.Contain("Starter is $12");
        _documents.Documents.Should().HaveCount(2);
    }

    [Fact]
    public async Task ACopy_GoesIntoAnotherProject_WithTheTitleGiven()
    {
        var original = await CreateAsync("Competitor brief");

        var response = await As(_owner).PostAsJsonAsync(Url(original, "/duplicate"), new { projectId = _research.Id, title = "  Brief for research " });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var copy = await response.Content.ReadFromJsonAsync<JsonElement>();
        copy.GetProperty("projectId").GetGuid().Should().Be(_research.Id);
        copy.GetProperty("title").GetString().Should().Be("Brief for research");
    }

    [Fact]
    public async Task TheDefaultTitle_IsCutToTheLongestATitleMayBe()
    {
        var original = await CreateAsync(new string('a', Document.MaxTitleLength));

        var copy = await (await As(_member).PostAsync(Url(original, "/duplicate"), null)).Content.ReadFromJsonAsync<JsonElement>();

        copy.GetProperty("title").GetString().Should().HaveLength(Document.MaxTitleLength).And.StartWith("Copy of aaa");
    }

    [Fact]
    public async Task Viewers_Outsiders_OtherWorkspacesProjects_AndTheTrash_AreRefused()
    {
        var original = await CreateAsync("Competitor brief");

        (await As(_viewer).PostAsync(Url(original, "/duplicate"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await As(_outsider).PostAsync(Url(original, "/duplicate"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_outsider).PostAsync(Url(original, "/duplicate", _other.Slug), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).PostAsJsonAsync(Url(original, "/duplicate"), new { projectId = _elsewhere.Id }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).PostAsJsonAsync(Url(original, "/duplicate"), new { title = "   " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).PostAsJsonAsync(Url(original, "/duplicate"), new { title = new string('x', 201) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).PostAsJsonAsync(Url(original, "/duplicate"), new { projectId = Guid.Empty }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).DeleteAsync(Url(original))).EnsureSuccessStatusCode();
        (await As(_member).PostAsync(Url(original, "/duplicate"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        _documents.Documents.Should().ContainSingle();
        _collab.Calls.Should().NotContain(c => c.StartsWith("render-reader", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImagesOfDocuments_AreCopiedForTheCopy_AndTheWorkspacesOwnFilesAreShownAsTheyAre()
    {
        var original = await CreateAsync("Competitor brief");
        var own = AddFile(original, "chart.png", [1, 2, 3]);
        var shared = AddFile(null, "logo.png", [4, 5]);
        var foreign = new DocumentFile(_other.Id, Guid.NewGuid(), "x.png", "image/png", 1, _outsider.Id);
        foreign.StoreInRow([9]);
        _files.Files.Add(foreign);
        _collab.ReaderRenders[original] = Render(
            Image(own.Id), Image(shared.Id), Image(foreign.Id),
            new { type = "paragraph", attrs = new { id = "p1" }, content = new object[] { new { type = "text", text = "Prices" } } });

        var response = await As(_member).PostAsync(Url(original, "/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var copied = _files.Files.Should().ContainSingle(f => f.DocumentId == id).Subject;
        copied.Name.Should().Be("chart.png");
        copied.ContentType.Should().Be("image/png");
        copied.Bytes.Should().Equal(1, 2, 3);
        copied.CreatedByUserId.Should().Be(_member.Id);
        var content = _collab.Created[id]!.Json!.Value;
        FileIds(content).Should().Equal(copied.Id, shared.Id, foreign.Id);
        content.GetProperty("content")[3].GetProperty("attrs").GetProperty("id").GetString().Should().Be("p1", "block IDs are kept");
    }

    [Fact]
    public async Task ImagesPastTheWorkspacesStorage_RefuseTheCopy()
    {
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Limited("storage_mb", 1));
        var original = new Document(_acme.Id, _roadmap.Id, "Brief", _member.Id);
        _documents.Documents.Add(original);
        var big = AddFile(original.Id, "big.png", new byte[16], size: WorkspaceStorage.BytesPerMb - 8);
        _collab.ReaderRenders[original.Id] = Render(Image(big.Id));

        var response = await As(_member).PostAsync(Url(original.Id, "/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("limit").GetString().Should().Be("storage_mb");
        _documents.Documents.Should().ContainSingle();
        _files.Files.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenSavingTheCopiedFileFails_ItRemovesTheNewObject()
    {
        await using var factory = Factory(new() { ["Storage:Provider"] = "s3", ["Storage:S3:Bucket"] = "b" });
        Seed(factory);
        var original = AddFile(Guid.NewGuid(), "chart.png", [1, 2, 3]);
        _files.SaveFailure = new InvalidOperationException("Save failed.");
        await using var scope = factory.Services.CreateAsyncScope();
        var copies = scope.ServiceProvider.GetRequiredService<DocumentFileCopies>();
        var caller = new WorkspaceCaller(_member, _acme, WorkspaceRole.Member);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            copies.CopyAsync(caller, DocumentFileInfo.Of(original), Guid.NewGuid(), default));

        _objects.Deleted.Should().ContainSingle();
        _objects.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheCollabServiceRefusesTheCopy_TheCopyGoes_AndItsStoredImageObjectsAreDeleted()
    {
        await using var factory = Factory(new() { ["Storage:Provider"] = "s3", ["Storage:S3:Bucket"] = "b" });
        Seed(factory);
        var original = new Document(_acme.Id, _roadmap.Id, "Brief", _member.Id);
        _documents.Documents.Add(original);
        var own = AddFile(original.Id, "chart.png", [1, 2, 3]);
        _collab.ReaderRenders[original.Id] = Render(Image(own.Id));
        _collab.OnCreate = (_, _) => throw new CollabRequestException(CollabErrorKind.InvalidRequest, 422, "Not a document.");

        var response = await OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"))
            .PostAsync(Url(original.Id, "/duplicate"), null);

        response.StatusCode.Should().Be((HttpStatusCode)422);
        _documents.Documents.Should().ContainSingle().Which.Should().Be(original);
        var key = _objects.Deleted.Should().ContainSingle().Subject;
        _objects.Objects.Should().BeEmpty();
        key.Should().StartWith($"files/{_acme.Id}/").And.NotEndWith(own.Id.ToString());
    }

    [Fact]
    public async Task TheDocumentsReaderView_CantBeRead_IsABadGateway()
    {
        var original = await CreateAsync("Competitor brief");
        _collab.Failure = new CollabUnavailableException("down");

        var response = await As(_member).PostAsync(Url(original, "/duplicate"), null);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _documents.Documents.Should().ContainSingle();
    }

    [Fact]
    public async Task ThePeopleACopyMentions_AreSettledAsTold()
    {
        var original = await CreateAsync("Competitor brief");
        _collab.ReaderRenders[original] = Render(new
        {
            type = "paragraph",
            content = new object[]
            {
                new { type = "mention", attrs = new { kind = "user", id = _owner.Id.ToString(), label = "Olivia" } },
                new { type = "mention", attrs = new { kind = "document", id = original.ToString(), label = "Brief" } }
            }
        });

        var response = await As(_member).PostAsync(Url(original, "/duplicate"), null);

        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var mention = _mentions.Mentions.Should().ContainSingle().Subject;
        mention.DocumentId.Should().Be(id);
        mention.UserId.Should().Be(_owner.Id);
        mention.NotifiedAt.Should().NotBeNull();
    }

    private ArxticApiFactory Factory(Dictionary<string, string?> settings) =>
        new(settings, services =>
        {
            services.AddSingleton<IProjectRepository>(_projects);
            services.AddSingleton<ISourceRepository>(new InMemorySourceRepository());
            services.AddSingleton<IDocumentRepository>(_documents);
            services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
            services.AddSingleton<IDocumentFileRepository>(_files);
            services.AddSingleton<IObjectStore>(_objects);
            services.AddSingleton<ICollabClient>(_collab);
            services.AddInMemoryLiveSections();
            services.AddSingleton<IDocumentMentionRepository>(_mentions);
        });

    private void Seed(ArxticApiFactory factory)
    {
        factory.Users.Users.AddRange([_owner, _member, _viewer, _outsider]);
        _acme = factory.Workspaces.AddTeam("Acme", _owner.Id);
        factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _other = factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _owner.Id);
        _research = new Project("Research", _acme.Id, _owner.Id);
        _elsewhere = new Project("Elsewhere", _other.Id, _outsider.Id);
        _projects.Projects.Clear();
        _projects.Projects.AddRange([_roadmap, _research, _elsewhere]);
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string Url(Guid? id = null, string suffix = "", string? slug = null) =>
        $"/api/workspaces/{slug ?? _acme.Slug}/documents" + (id is null ? "" : $"/{id}") + suffix;

    private async Task<Guid> CreateAsync(string title, string markdown = "Starter is $12")
    {
        var response = await As(_member).PostAsJsonAsync(Url(), new { projectId = _roadmap.Id, title, content = new { markdown } });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private DocumentFile AddFile(Guid? documentId, string name, byte[] bytes, long? size = null)
    {
        var file = new DocumentFile(_acme.Id, documentId, name, "image/png", size ?? bytes.LongLength, _member.Id);
        file.StoreInRow(bytes);
        _files.Files.Add(file);
        return file;
    }

    private static object Image(Guid fileId) => new { type = "image", attrs = new { fileId = fileId.ToString(), alt = "" } };

    private static CollabRender Render(params object[] blocks) =>
        new(JsonSerializer.SerializeToElement(new { type = "doc", content = blocks }), "render-reader");

    private static List<Guid> FileIds(JsonElement content) =>
        content.GetProperty("content").EnumerateArray()
            .Where(b => b.GetProperty("type").GetString() == "image")
            .Select(b => b.GetProperty("attrs").GetProperty("fileId").GetGuid()).ToList();
}
