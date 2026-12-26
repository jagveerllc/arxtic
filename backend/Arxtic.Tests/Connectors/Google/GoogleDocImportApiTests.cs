using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.Sharing;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// <c>POST documents/import-google</c> (CONTRACTS C36.5): a Google Doc exported from Drive as a Word file through the
/// account it was picked with, then imported by C24.1's path (collab converts it, its images become files). Access is
/// checked before Google is asked; Google's refusals become the import's problems.
/// </summary>
public sealed class GoogleDocImportApiTests : IAsyncLifetime
{
    private const string DocId = "1docPolicy0123456789";
    private static readonly byte[] Word = WordFile();
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3];

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryDocumentFileRepository _files = new();
    private readonly FakeCollabClient _collab = new();
    private readonly FakeGoogle _google = new();
    private readonly FakeCredentialAccess _credentials = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;
    private Project _elsewhere = null!;

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _factory = new ArxticApiFactory(
            new() { ["Documents:MaxDocxImportBytes"] = "65536" },
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentVersionRepository>(new InMemoryDocumentVersionRepository());
                services.AddSingleton<IDocumentFileRepository>(_files);
                services.AddSingleton<IObjectStore>(new InMemoryObjectStore());
                services.AddSingleton<IDocumentSearch>(new FakeDocumentSearch());
                services.AddSingleton<ICollabClient>(_collab);
                services.AddInMemoryLiveSections();
                services.AddSingleton<ICredentialAccess>(_credentials);
                services.AddSingleton<IProjectAccountRepository>(_google.Accounts);
                services.AnswerOutbound(() => _google.Handler);
            });

        _acme = _factory.Workspaces.AddTeam("Acme", _member.Id);
        _factory.Users.Users.AddRange([_member, _viewer]);
        _factory.Workspaces.Members.RemoveAll(m => m.WorkspaceId == _acme.Id);
        _factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        var other = _factory.Workspaces.AddTeam("Other", Guid.NewGuid());
        _elsewhere = new Project("Elsewhere", other.Id, Guid.NewGuid());
        _projects.Projects.AddRange([_roadmap, _elsewhere]);
        _credentials.With(_roadmap.Id, ConnectorType.GoogleDrive, FakeGoogle.Token, CredentialKind.OAuth, accountId: "google-user-1");
        _credentials.With(_elsewhere.Id, ConnectorType.GoogleDrive, FakeGoogle.Token, CredentialKind.OAuth, accountId: "google-user-1");
        _google.Add(new FakeDriveFile(DocId, "Travel policy", GoogleDriveReader.DocMime) { Docx = Word });
        _google.Pick(_roadmap.Id);
        _google.Pick(_elsewhere.Id);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AGoogleDoc_IsImported_WithItsImages_AndTitledAfterTheDoc()
    {
        _collab.DocxImport = new CollabDocxImport(
            JsonDocument.Parse("""
                {"type":"doc","content":[
                  {"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"Travel policy"}]},
                  {"type":"image","attrs":{"fileId":"arxtic-import:0","alt":"Map"}}]}
                """).RootElement.Clone(),
            [new CollabImportedImage("arxtic-import:0", "image/png", Png)],
            ["An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported."]);

        var response = await Import(As(_member), DocId);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = document.GetProperty("id").GetGuid();
        response.Headers.Location!.ToString().Should().Be($"/api/workspaces/{_acme.Slug}/documents/{id}");
        document.GetProperty("title").GetString().Should().Be("Travel policy");
        document.GetProperty("projectId").GetGuid().Should().Be(_roadmap.Id);
        document.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(
            "An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported.");

        _collab.DocxImports.Should().ContainSingle().Which.Should().Equal(Word);
        var image = _files.Files.Should().ContainSingle().Subject;
        (image.DocumentId, image.ContentType).Should().Be((id, "image/png"));
        _collab.Created[id]!.Json!.Value.GetRawText().Should().Contain($"\"fileId\":\"{image.Id:D}\"");

        _google.Requests.Select(r => Uri.UnescapeDataString(r.RequestUri!.PathAndQuery)).Should().Equal(
            $"/drive/v3/files/{DocId}?fields=id,name,mimeType,version,trashed,size&supportsAllDrives=true",
            $"/drive/v3/files/{DocId}/export?mimeType={DocxFiles.ContentType}");
        _google.Requests.Should().OnlyContain(r => r.Headers.Authorization!.Parameter == FakeGoogle.Token);
    }

    [Fact]
    public async Task ADocNobodyPickedForTheProject_Is422GoogleFileUnavailable()
    {
        var project = new Project("Unconnected", _acme.Id, _member.Id);
        _projects.Projects.Add(project);

        var response = await Import(As(_member), DocId, project.Id);

        await Problem(response, HttpStatusCode.UnprocessableEntity, "google-file-unavailable",
            "This project can't open that file. Choose it in Google Drive again.");
        _google.Requests.Should().BeEmpty();
        _collab.DocxImports.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAccountToConnectAgain_It409s()
    {
        _credentials.Throws(_roadmap.Id, ConnectorType.GoogleDrive, new ConnectAgainException("ada@example.com"));

        await Problem(await Import(As(_member), DocId), HttpStatusCode.Conflict, "connect-again", "ada@example.com isn't connected any more. Connect it again.");
    }

    [Fact]
    public async Task AViewer_OrAnotherWorkspacesProject_IsRefused_BeforeGoogleIsAsked()
    {
        (await Import(As(_viewer), DocId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Import(As(_member), DocId, _elsewhere.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Import(As(_member), DocId, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);

        _google.Requests.Should().BeEmpty();
        _credentials.Gets.Should().Be(0);
        _collab.DocxImports.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("https://docs.google.com/document/d/1docPolicy0123456789")]
    public async Task AnythingButAFileId_Is400(string file)
    {
        (await Import(As(_member), file)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _google.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherKindOfFile_Is415()
    {
        _google.Add(new FakeDriveFile("1sheetPrices012345678", "Prices", GoogleDriveReader.SheetMime));
        _google.Pick(_roadmap.Id);

        var response = await Import(As(_member), "1sheetPrices012345678");

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("unsupported-file-type");
        problem.GetProperty("allowed").EnumerateArray().Select(a => a.GetString()).Should().Equal(GoogleDriveReader.DocMime);
        _google.Paths.Should().ContainSingle("nothing is exported");
    }

    [Theory]
    [InlineData("404", "Google Drive answered 404: the file is gone, or isn't shared with this account.")]
    [InlineData("403", "Google Drive answered 403: this account can't read the file.")]
    [InlineData("trashed", "The file is in Google Drive's trash.")]
    public async Task AFileDriveWontGive_Is422GoogleFileUnavailable(string kind, string detail)
    {
        if (kind == "404")
            _google.Fail(DocId, () => FakeGoogle.Fixture(HttpStatusCode.NotFound, "error-404.json"));
        else if (kind == "403")
            _google.Fail("/export", () => FakeGoogle.DriveError(HttpStatusCode.Forbidden, "insufficientFilePermissions", "secret-detail"));
        else
            _google.Files.Single().Trashed = true;

        var response = await Import(As(_member), DocId);

        await Problem(response, HttpStatusCode.UnprocessableEntity, "google-file-unavailable", detail);
        _collab.DocxImports.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExportOverTheWordImportCap_Is413()
    {
        _google.Files.Single().Docx = new byte[70_000];
        (await Import(As(_member), DocId)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        _google.Fail("/export", () => FakeGoogle.DriveError(HttpStatusCode.Forbidden, "exportSizeLimitExceeded", "This file is too large to be exported."));
        var refused = await Import(As(_member), DocId);
        await Problem(refused, HttpStatusCode.RequestEntityTooLarge, "file-too-large", "The exported Google Doc is larger than the limit of 64 KiB.");
        _collab.DocxImports.Should().BeEmpty();
    }

    [Theory]
    [InlineData("429")]
    [InlineData("500")]
    public async Task GoogleFailingOrRateLimiting_Is502GoogleUnavailable(string kind)
    {
        _google.Fail("/export", () => kind == "429" ? FakeGoogle.RateLimited(30) : FakeGoogle.Json(HttpStatusCode.InternalServerError, "<p>secret-detail</p>"));

        var response = await Import(As(_member), DocId);

        await Problem(response, HttpStatusCode.BadGateway, "google-unavailable",
            kind == "429" ? "Google is rate-limiting requests; try again in a minute." : "Google Drive answered 500.");
    }

    // ---- Helpers ----

    private Task<HttpResponseMessage> Import(HttpClient client, string file, Guid? projectId = null) =>
        client.PostAsJsonAsync($"/api/workspaces/{_acme.Slug}/documents/import-google", new { projectId = projectId ?? _roadmap.Id, file });

    private static async Task Problem(HttpResponseMessage response, HttpStatusCode status, string type, string detail)
    {
        response.StatusCode.Should().Be(status);
        var body = await response.Content.ReadAsStringAsync();
        var problem = JsonDocument.Parse(body).RootElement;
        (problem.GetProperty("type").GetString(), problem.GetProperty("detail").GetString()).Should().Be((type, detail));
        body.Should().NotContain("secret-detail").And.NotContain("File not found").And.NotContain(FakeGoogle.Token);
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    /// <summary>A minimal Word package, as Drive's export answers one.</summary>
    private static byte[] WordFile()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var contentTypes = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                $"<Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"{DocxFiles.MainPartContentType}\"/></Types>";
            foreach (var (name, text) in new[] { ("[Content_Types].xml", contentTypes), ("word/document.xml", "<w:document/>") })
            {
                var entry = zip.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }
}
