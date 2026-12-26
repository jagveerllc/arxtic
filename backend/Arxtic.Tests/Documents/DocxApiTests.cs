using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.Sharing;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// DOCX import and export through the API (CONTRACTS C24), with the collab service faked: recognizing a Word file, the caps,
/// storing its images as files of the new document and rewriting their references, warnings, refusals, permissions and the
/// rate limit; and the export with the images the caller may see, for members and guests.
/// </summary>
public sealed class DocxApiTests : IAsyncLifetime
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3];
    private static readonly byte[] Gif = "GIF89a\u0002\u0000\u0003\u0000"u8.ToArray();
    private const string Docx = DocxFiles.ContentType;

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryDocumentFileRepository _files = new();
    private readonly InMemoryObjectStore _objects = new();
    private readonly FakeCollabClient _collab = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;
    private Document _brief = null!;

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _factory = Factory(new() { ["Storage:MaxFileBytes"] = "4096", ["Documents:MaxDocxImportBytes"] = "65536" });
        Seed(_factory);
        return Task.CompletedTask;
    }

    private void Seed(ArxticApiFactory factory)
    {
        _acme = factory.Workspaces.AddTeam("Acme", _member.Id);
        factory.Users.Users.AddRange([_member, _viewer]);
        factory.Workspaces.Members.RemoveAll(m => m.WorkspaceId == _acme.Id);
        factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _projects.Projects.Add(_roadmap);
        _brief = new Document(_acme.Id, _roadmap.Id, "Pricing brief", _member.Id);
        _documents.Documents.Add(_brief);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // ---- import ----

    [Fact]
    public async Task ADocxImport_StoresItsImages_AsFilesOfTheNewDocument_AndPointsTheContentAtThem()
    {
        _collab.DocxImport = Converted(
            """
            {"type":"doc","content":[
              {"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"Plan"}]},
              {"type":"image","attrs":{"fileId":"arxtic-import:0","alt":"Chart"}},
              {"type":"bulletList","content":[{"type":"listItem","content":[
                {"type":"paragraph"},{"type":"image","attrs":{"fileId":"arxtic-import:1","alt":"Too big"}}]}]},
              {"type":"image","attrs":{"fileId":"arxtic-import:7","alt":"Not this import's"}},
              {"type":"image","attrs":{"fileId":"0f8fad5b-d9cb-469f-a165-70867728950e"}}]}
            """,
            [new CollabImportedImage("arxtic-import:0", "image/png", Png), new CollabImportedImage("arxtic-import:1", "image/gif", [.. Gif, .. new byte[5000]])],
            ["An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported."]);
        var file = WordFile();

        var response = await Import(As(_member), "Quarterly plan.docx", Docx, file);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = document.GetProperty("id").GetGuid();
        document.GetProperty("title").GetString().Should().Be("Quarterly plan");
        document.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(
            "An image in EMF was left out: only PNG, JPEG, GIF and WebP images are imported.",
            "An image of 4 KiB was left out: files are at most 4 KiB here.");
        _collab.DocxImports.Should().ContainSingle().Which.Should().Equal(file);
        _collab.Calls.Should().Equal("import Docx", $"create {id} Import");

        var stored = _files.Files.Should().ContainSingle().Subject;
        stored.DocumentId.Should().Be(id);
        stored.WorkspaceId.Should().Be(_acme.Id);
        stored.ContentType.Should().Be("image/png");
        stored.Name.Should().Be("image-0.png");
        stored.Bytes.Should().Equal(Png);

        var content = _collab.Created[id]!.Json!.Value.GetRawText();
        content.Should().Contain($"\"fileId\":\"{stored.Id:D}\"").And.NotContain("arxtic-import").And.NotContain("0f8fad5b");
        var blocks = _collab.Created[id]!.Json!.Value.GetProperty("content").EnumerateArray().Select(b => b.GetProperty("type").GetString());
        blocks.Should().Equal("heading", "image", "bulletList", "paragraph", "paragraph");
    }

    [Fact]
    public async Task AWordFile_IsRecognizedByItsBytes_AndAnythingElseIs415()
    {
        var member = As(_member);

        (await Import(member, "report.docx", Docx, "not a zip"u8.ToArray())).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Import(member, "sheet.docx", Docx, Zip(("[Content_Types].xml", ContentTypes("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")))))
            .StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Import(member, "bare.docx", Docx, Zip(("word/document.xml", "<w:document/>")))).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var dtd = ContentTypes(DocxFiles.MainPartContentType).Replace("<Types", "<!DOCTYPE Types [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><Types", StringComparison.Ordinal);
        (await Import(member, "dtd.docx", Docx, Zip(("[Content_Types].xml", dtd)))).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var huge = ContentTypes(DocxFiles.MainPartContentType).Replace("<Types", $"<!-- {new string(' ', 300 * 1024)} --><Types", StringComparison.Ordinal);
        (await Import(member, "huge-types.docx", Docx, Zip(("[Content_Types].xml", huge)))).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var unsupported = await Import(member, "deck.pptx", "application/octet-stream", WordFile());
        unsupported.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await unsupported.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("allowed").EnumerateArray().Select(a => a.GetString())
            .Should().Contain(Docx);
        _collab.DocxImports.Should().BeEmpty();

        // Without an extension, a Word file is taken by its claimed type or its bytes.
        (await Import(member, "upload", "application/octet-stream", WordFile())).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Import(member, "upload", Docx, WordFile())).StatusCode.Should().Be(HttpStatusCode.Created);
        _collab.DocxImports.Should().HaveCount(2);
    }

    [Fact]
    public async Task ADocxOverItsCap_Is413_WithTheCap_WhileMarkdownKeeps2MiB()
    {
        var member = As(_member);
        var big = WordFile(padding: 70 * 1024);
        big.Length.Should().BeGreaterThan(65536);

        var refused = await Import(member, "big.docx", Docx, big);

        refused.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("file-too-large");
        problem.GetProperty("max").GetInt64().Should().Be(65536);
        var markdown = await Import(member, "notes.md", "text/markdown", new byte[2 * 1024 * 1024 + 1]);
        markdown.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await markdown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("max").GetInt64().Should().Be(2 * 1024 * 1024, "Markdown keeps its 2 MiB");
        _collab.DocxImports.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CollabErrorKind.TooLargeToConvert, 413, "too-large-to-convert", "The file has more than 1000 parts: 1004.")]
    [InlineData(CollabErrorKind.InvalidRequest, 422, "invalid-content", "The file has an XML document type or entity declaration, which Word documents never have.")]
    public async Task CollabRefusals_MapToTheirProblems_AndCreateNothing(CollabErrorKind kind, int status, string type, string detail)
    {
        _collab.Failure = new CollabRequestException(kind, status, detail);

        var response = await Import(As(_member), "bomb.docx", Docx, WordFile());

        ((int)response.StatusCode).Should().Be(status);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be(type);
        problem.GetProperty("detail").GetString().Should().Contain(detail, "a Word file's cap or refusal is named");
        _documents.Documents.Should().ContainSingle().Which.Should().Be(_brief);
        _files.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task ADocxImport_PastTheWorkspacesStorage_KeepsItsTextButNotItsImages()
    {
        TestWorkspaces.SetPlan(_acme, TestWorkspaces.Limited("storage_mb", 1));
        AddFile(_acme.Id, _brief.Id, "big.pdf", "application/pdf", [], size: 1024 * 1024 - 8);
        _collab.DocxImport = Converted(
            """{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Plan"}]},{"type":"image","attrs":{"fileId":"arxtic-import:0"}}]}""",
            [new CollabImportedImage("arxtic-import:0", "image/png", Png)], []);

        var response = await Import(As(_member), "plan.docx", Docx, WordFile());

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        document.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(
            "The image was left out: this workspace has used its file storage.");
        _files.Files.Should().ContainSingle("only the file that was there");
        _collab.Created[document.GetProperty("id").GetGuid()]!.Json!.Value.GetRawText().Should().Contain("Plan");
    }

    [Fact]
    public async Task WhenTheCreateFails_TheDocumentGoes_AndItsStoredImageObjectsAreDeleted()
    {
        await using var factory = Factory(new() { ["Storage:Provider"] = "s3", ["Storage:S3:Bucket"] = "b" });
        Seed(factory);
        _collab.DocxImport = Converted("""{"type":"doc","content":[{"type":"image","attrs":{"fileId":"arxtic-import:0"}}]}""",
            [new CollabImportedImage("arxtic-import:0", "image/png", Png)], []);
        _collab.OnCreate = (_, _) => throw new CollabUnavailableException("collab went away");

        var response = await Import(OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max")), "plan.docx", Docx, WordFile());

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _documents.Documents.Should().NotContain(d => d.Title == "plan");
        var key = _objects.Deleted.Should().ContainSingle().Subject;
        key.Should().StartWith($"files/{_acme.Id}/");
    }

    [Fact]
    public async Task Viewers_CantImport_AndTheBodyIsNeverRead()
    {
        var response = await Import(As(_viewer), "plan.docx", Docx, WordFile());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _collab.DocxImports.Should().BeEmpty();
    }

    [Fact]
    public async Task DocxImports_ShareTheImportRateLimit()
    {
        var member = As(_member);
        for (var i = 0; i < 20; i++)
            (await Import(member, $"plan {i}.docx", Docx, WordFile())).StatusCode.Should().Be(HttpStatusCode.Created);

        var limited = await Import(member, "late.docx", Docx, WordFile());

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await limited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("rate-limited");
        _collab.DocxImports.Should().HaveCount(20);
    }

    [Fact]
    public void TheCap_IsValidated_AtMost20MiB()
    {
        var validator = new DocumentsOptionsValidator();
        validator.Validate(null, new DocumentsOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new DocumentsOptions { MaxDocxImportBytes = 20 * 1024 * 1024 }).Succeeded.Should().BeTrue();
        validator.Validate(null, new DocumentsOptions { MaxDocxImportBytes = 20 * 1024 * 1024 + 1 }).Failed.Should().BeTrue();
        validator.Validate(null, new DocumentsOptions { MaxDocxImportBytes = 0 }).Failed.Should().BeTrue();
        _factory.Services.GetRequiredService<IOptions<DocumentsOptions>>().Value.MaxDocxImportBytes.Should().Be(65536);
    }

    // ---- export ----

    [Fact]
    public async Task ADocxExport_IsAnAttachment_WithTheImagesTheDocumentShows_ThatTheCallerMaySee()
    {
        var chart = AddFile(_acme.Id, _brief.Id, "chart.png", "image/png", Png);
        var logo = AddFile(_acme.Id, null, "logo.gif", "image/gif", Gif);
        var theirs = AddFile(Guid.NewGuid(), null, "theirs.png", "image/png", Png);
        var pdf = AddFile(_acme.Id, _brief.Id, "terms.pdf", "application/pdf", "%PDF-1.7"u8.ToArray());
        var huge = AddFile(_acme.Id, _brief.Id, "huge.png", "image/png", Png, size: DocxExportImages.MaxBytes + 1);
        // The live document now includes images the stored projection does not have yet.
        _collab.LiveProjections[_brief.Id] = FakeCollabClient.ProjectionOf("Body") with
        {
            Files = [chart.Id, logo.Id, theirs.Id, pdf.Id, huge.Id]
        };

        var response = await As(_viewer).GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=docx");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(Docx);
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("Pricing brief.docx");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("sandbox");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(FakeCollabClient.DocxExportBytes);

        var (documentId, images) = _collab.DocxExports.Should().ContainSingle().Subject;
        documentId.Should().Be(_brief.Id);
        images.Keys.Should().BeEquivalentTo([chart.Id, logo.Id]);
        images[chart.Id].Should().BeEquivalentTo(new CollabExportImage("image/png", Png));
        images[logo.Id].ContentType.Should().Be("image/gif");
    }

    [Fact]
    public async Task ADocxExport_MapsCollabRefusals_AndKeepsTheExportLimit()
    {
        _collab.Failure = new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "The Word file would be larger than 64 MiB.");
        _collab.FailuresLeft = 1;
        var tooBig = await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=docx");
        tooBig.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await tooBig.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("too-large-to-convert");

        var viewer = As(_viewer);
        for (var i = 0; i < 10; i++)
            (await viewer.GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=docx")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=docx")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await viewer.GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=pdf")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/documents/{_brief.Id}/export?format=pdf")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AGuest_ExportsDocx_WithTheImagesTheDocumentShows_FromItsWorkspaceOnly()
    {
        await using var h = new SharingHarness();
        h.Share(h.Doc, h.Gwen, ShareAccess.View);
        var own = new DocumentFile(h.Doc.WorkspaceId, h.Doc.Id, "own.png", "image/png", Png.Length, h.Owner.Id);
        var shown = new DocumentFile(h.Doc.WorkspaceId, null, "shown.png", "image/png", Png.Length, h.Owner.Id);
        var foreign = new DocumentFile(Guid.NewGuid(), null, "foreign.png", "image/png", Png.Length, h.Owner.Id);
        foreach (var f in new[] { own, shown, foreign })
            f.StoreInRow(Png);
        h.Files.Files.AddRange([own, shown, foreign]);
        h.Documents.Projections[h.Doc.Id] = (FakeCollabClient.ProjectionOf("Body") with { Files = [own.Id, shown.Id, foreign.Id] }, DateTime.UtcNow);

        var response = await h.As(h.Gwen).GetAsync($"/api/shared/documents/{h.Doc.Id}/export?format=docx");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(Docx);
        h.Collab.DocxExports.Should().ContainSingle().Which.Images.Keys.Should().BeEquivalentTo([own.Id, shown.Id]);
        (await h.As(h.Tess).GetAsync($"/api/shared/documents/{h.Doc.Id}/export?format=docx")).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "someone it isn't shared with");
    }

    [Fact]
    public async Task AGuestCannotExportAnImagePastTheDownloadLimit_ButAMemberCan()
    {
        await using var h = new SharingHarness();
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Limited("monthly_delivery_mb", 0));
        h.Share(h.Doc, h.Gwen, ShareAccess.View);
        var image = new DocumentFile(h.Doc.WorkspaceId, h.Doc.Id, "image.png", "image/png", Png.Length, h.Owner.Id);
        image.StoreInRow(Png);
        h.Files.Files.Add(image);
        h.Documents.Projections[h.Doc.Id] = (FakeCollabClient.ProjectionOf("Body") with { Files = [image.Id] }, DateTime.UtcNow);
        var url = $"/api/shared/documents/{h.Doc.Id}/export?format=docx";

        var refused = await h.As(h.Gwen).GetAsync(url);
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        h.Collab.DocxExports.Should().BeEmpty();
        (await h.As(h.Owner).GetAsync(url)).EnsureSuccessStatusCode();
        h.Collab.DocxExports.Should().ContainSingle().Which.Images.Keys.Should().BeEquivalentTo([image.Id]);
    }

    // ---- helpers ----

    private static CollabDocxImport Converted(string json, IReadOnlyList<CollabImportedImage> images, IReadOnlyList<string> warnings) =>
        new(JsonDocument.Parse(json).RootElement.Clone(), images, warnings);

    private static string ContentTypes(string main) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        $"<Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"{main}\"/></Types>";

    /// <summary>A minimal Word package; <paramref name="padding"/> adds a stored part of that many random bytes.</summary>
    private static byte[] WordFile(int padding = 0)
    {
        var parts = new List<(string, string)> { ("[Content_Types].xml", ContentTypes(DocxFiles.MainPartContentType)), ("word/document.xml", "<w:document/>") };
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in parts)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
            if (padding > 0)
            {
                using var stream = zip.CreateEntry("word/media/noise.png", CompressionLevel.NoCompression).Open();
                stream.Write(Enumerable.Range(0, padding).Select(i => (byte)Random.Shared.Next(256)).ToArray());
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Zip(params (string Name, string Text)[] parts)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in parts)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    private DocumentFile AddFile(Guid workspaceId, Guid? documentId, string name, string type, byte[] bytes, long? size = null)
    {
        var file = new DocumentFile(workspaceId, documentId, name, type, size ?? bytes.Length, _member.Id);
        file.StoreInRow(bytes);
        _files.Files.Add(file);
        return file;
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private Task<HttpResponseMessage> Import(HttpClient client, string name, string type, byte[] content)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        form.Add(file, "file", name);
        form.Add(new StringContent(_roadmap.Id.ToString()), "projectId");
        return client.PostAsync($"/api/workspaces/{_acme.Slug}/documents/import", form);
    }

    private ArxticApiFactory Factory(Dictionary<string, string?> settings) =>
        new(
            settings,
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(new InMemorySourceRepository());
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentVersionRepository>(new InMemoryDocumentVersionRepository());
                services.AddSingleton<IDocumentFileRepository>(_files);
                services.AddSingleton<IObjectStore>(_objects);
                services.AddSingleton<IDocumentSearch>(new FakeDocumentSearch());
                services.AddSingleton<ICollabClient>(_collab);
                services.AddInMemoryLiveSections();
            });
}
