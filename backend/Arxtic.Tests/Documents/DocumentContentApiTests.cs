using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// The document content routes (CONTRACTS C12) in memory, the collab service, the object store and search faked: versions, files,
/// import, export and search, each with Viewer and other-workspace cases.
/// </summary>
public sealed class DocumentContentApiTests : IAsyncLifetime
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemoryDocumentVersionRepository _versions = new();
    private readonly InMemoryDocumentFileRepository _files = new();
    private readonly InMemoryObjectStore _objects = new();
    private readonly FakeDocumentSearch _search = new();
    private readonly FakeCollabClient _collab = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly User _viewer = new("user|vera", "Vera", "vera@example.com");
    private readonly User _outsider = new("user|otto", "Otto", "otto@example.com");
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Workspace _other = null!;
    private Project _roadmap = null!;
    private Project _otherProject = null!;
    private Document _brief = null!;
    private Document _elsewhere = null!;

    public Task InitializeAsync()
    {
        _collab.Store = _documents;
        _collab.VersionStore = _versions;
        _factory = Factory(new() { ["Storage:MaxFileBytes"] = "4096" });
        _acme = _factory.Workspaces.AddTeam("Acme", _member.Id);
        _factory.Users.Users.AddRange([_member, _viewer, _outsider]);
        _factory.Workspaces.Members.RemoveAll(m => m.WorkspaceId == _acme.Id); // a Member, not the Owner
        _factory.Workspaces.AddMember(_acme, _member, WorkspaceRole.Member);
        _factory.Workspaces.AddMember(_acme, _viewer, WorkspaceRole.Viewer);
        _other = _factory.Workspaces.AddTeam("Other", _outsider.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _otherProject = new Project("Elsewhere", _other.Id, _outsider.Id);
        _projects.Projects.AddRange([_roadmap, _otherProject]);
        _brief = new Document(_acme.Id, _roadmap.Id, "Pricing brief", _member.Id);
        _elsewhere = new Document(_other.Id, _otherProject.Id, "Their plan", _outsider.Id);
        _documents.Documents.AddRange([_brief, _elsewhere]);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // ---- Versions ----

    [Fact]
    public async Task Versions_AreListedNewestFirst_AndReadWithTheirContent_ByViewersToo()
    {
        var first = _versions.Add(_brief.Id, DocumentVersionReason.Created, editors: _member.Id);
        var second = _versions.Add(_brief.Id, DocumentVersionReason.Named, "Before launch", _member.Id, Guid.NewGuid());
        _versions.Add(_elsewhere.Id, DocumentVersionReason.Created);
        var viewer = As(_viewer);

        var list = await viewer.GetFromJsonAsync<JsonElement>(Url(_brief.Id, "/versions"));
        list.EnumerateArray().Select(v => v.GetProperty("number").GetInt32()).Should().Equal(2, 1);
        var latest = list[0];
        latest.GetProperty("id").GetGuid().Should().Be(second.Id);
        latest.GetProperty("reason").GetString().Should().Be("Named");
        latest.GetProperty("name").GetString().Should().Be("Before launch");
        latest.GetProperty("editors").EnumerateArray().Select(e => e.GetProperty("name").GetString()).Should().Equal("Max", "Unknown user");
        latest.GetProperty("suggestionId").ValueKind.Should().Be(JsonValueKind.Null);

        var detail = await viewer.GetFromJsonAsync<JsonElement>(Url(_brief.Id, $"/versions/{first.Id}"));
        detail.GetProperty("version").GetProperty("number").GetInt32().Should().Be(1);
        detail.GetProperty("content").GetProperty("type").GetString().Should().Be("doc");
        detail.GetProperty("markdown").GetString().Should().Be("Version 1");
    }

    [Fact]
    public async Task AVersion_IsItsAcceptedView_ForViewers_AndWhole_ForMembers()
    {
        const string ai = "9a8b7c6d-5e4f-4a3b-8c1d-0e9f8a7b6c5d";
        var version = _versions.AddContent(_brief.Id, """
            {"type":"doc","content":[
              {"type":"paragraph","attrs":{"id":"p1"},"content":[
                {"type":"text","text":"Price: "},
                {"type":"text","text":"$12","marks":[{"type":"suggestionDelete","attrs":{"suggestionId":"@ai"}}]},
                {"type":"text","text":"PENDING-$15","marks":[{"type":"suggestionInsert","attrs":{"suggestionId":"@ai"}}]}]},
              {"type":"paragraph","attrs":{"id":"p2","suggestion":{"id":"@ai","op":"insert"}},"content":[{"type":"text","text":"PENDING block"}]}]}
            """.Replace("@ai", ai, StringComparison.Ordinal));

        var viewer = await As(_viewer).GetFromJsonAsync<JsonElement>(Url(_brief.Id, $"/versions/{version.Id}"));
        var member = await As(_member).GetFromJsonAsync<JsonElement>(Url(_brief.Id, $"/versions/{version.Id}"));

        var seen = viewer.GetProperty("content");
        seen.GetRawText().Should().NotContain("PENDING").And.NotContain("suggestionInsert").And.NotContain("suggestionDelete");
        seen.GetProperty("content").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("content").EnumerateArray().Select(t => t.GetProperty("text").GetString()).Should().Equal("Price: ", "$12");
        member.GetProperty("content").GetRawText().Should().Contain("PENDING-$15").And.Contain("PENDING block");
    }

    [Fact]
    public async Task Versions_OfAnotherDocumentOrWorkspace_AreNotFound()
    {
        var theirs = _versions.Add(_elsewhere.Id, DocumentVersionReason.Created);
        var mine = _versions.Add(_brief.Id, DocumentVersionReason.Created);

        (await As(_member).GetAsync(Url(_brief.Id, $"/versions/{theirs.Id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).PostAsync(Url(_brief.Id, $"/versions/{theirs.Id}/restore"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).GetAsync(Url(_elsewhere.Id, "/versions"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_outsider).GetAsync(Url(_brief.Id, "/versions"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_outsider).GetAsync(Url(_brief.Id, $"/versions/{mine.Id}", _other.Slug))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_outsider).PostAsJsonAsync(Url(_brief.Id, "/versions", _other.Slug), new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _collab.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task NamingAVersion_GoesThroughTheCollabService_AndReturnsIt()
    {
        var response = await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = "  Before launch  " });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var version = await response.Content.ReadFromJsonAsync<JsonElement>();
        version.GetProperty("name").GetString().Should().Be("Before launch");
        version.GetProperty("reason").GetString().Should().Be("Named");
        version.GetProperty("editors")[0].GetProperty("name").GetString().Should().Be("Max");
        response.Headers.Location!.ToString().Should().EndWith($"/versions/{version.GetProperty("id").GetGuid()}");
        _collab.Calls.Should().Equal($"version {_brief.Id} Before launch");
    }

    [Fact]
    public async Task RestoringAVersion_RecordsARestoreVersion_AndAnEdit()
    {
        var old = _versions.Add(_brief.Id, DocumentVersionReason.Created);
        var before = _brief.LastEditedAt;
        await Task.Delay(5);

        var response = await As(_member).PostAsync(Url(_brief.Id, $"/versions/{old.Id}/restore"), null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var version = await response.Content.ReadFromJsonAsync<JsonElement>();
        version.GetProperty("reason").GetString().Should().Be("Restore");
        version.GetProperty("number").GetInt32().Should().Be(2);
        _collab.Calls.Should().Equal($"restore {_brief.Id} {old.Id}");
        _brief.LastEditedAt.Should().BeAfter(before!.Value);
    }

    [Fact]
    public async Task Viewers_AndTrashedDocuments_CantNameOrRestore()
    {
        var old = _versions.Add(_brief.Id, DocumentVersionReason.Created);

        (await As(_viewer).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await As(_viewer).PostAsync(Url(_brief.Id, $"/versions/{old.Id}/restore"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _brief.MoveToTrash(DateTime.UtcNow);
        (await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = "Late" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await As(_member).PostAsync(Url(_brief.Id, $"/versions/{old.Id}/restore"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await As(_member).GetAsync(Url(_brief.Id, "/versions"))).StatusCode.Should().Be(HttpStatusCode.OK, "history stays readable in the trash");
        _collab.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task NamingAVersion_NeedsAName_AndMapsCollabRefusals()
    {
        (await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = new string('n', 201) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _collab.Failure = new CollabRequestException(CollabErrorKind.NotFound, 404, "no such document");
        var missing = await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = "X" });
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("content-not-found");

        _collab.Failure = new CollabUnavailableException("down");
        (await As(_member).PostAsJsonAsync(Url(_brief.Id, "/versions"), new { name = "X" })).StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    // ---- Files ----

    [Fact]
    public async Task AnImage_IsStored_AndServedInline_WithSafeHeaders()
    {
        var response = await Upload(As(_member), "chart.png", "image/png", Png, documentId: _brief.Id);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var file = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = file.GetProperty("id").GetGuid();
        file.GetProperty("url").GetString().Should().Be($"/api/workspaces/{_acme.Slug}/files/{id}");
        file.GetProperty("name").GetString().Should().Be("chart.png");
        file.GetProperty("contentType").GetString().Should().Be("image/png");
        file.GetProperty("size").GetInt64().Should().Be(Png.Length);
        var stored = _files.Files.Single();
        stored.Bytes.Should().Equal(Png, "the database provider keeps the bytes in the row");
        stored.DocumentId.Should().Be(_brief.Id);

        var download = await As(_viewer).GetAsync(file.GetProperty("url").GetString());
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(Png);
        download.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        download.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        download.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("sandbox");
        download.Headers.CacheControl!.Private.Should().BeTrue();
    }

    [Fact]
    public async Task AnythingButAnImage_IsServedAsAnAttachment()
    {
        var response = await Upload(As(_member), "notes.md", "text/markdown", "# Notes\n"u8.ToArray());
        var url = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();

        var download = await As(_member).GetAsync(url);

        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        download.Content.Headers.ContentDisposition.FileNameStar.Should().Be("notes.md");
        download.Content.Headers.ContentType!.ToString().Should().Be("text/markdown; charset=utf-8");
        _files.Files.Single().DocumentId.Should().BeNull("a file may belong to the workspace only");
    }

    [Theory]
    [InlineData("drawing.svg", "image/svg+xml", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    [InlineData("evil.png", "image/png", "<html><script>alert(1)</script></html>")]
    [InlineData("page.html", "text/html", "<p>hi</p>")]
    [InlineData("tool.exe", "application/octet-stream", "MZ\u0090")]
    public async Task UnsupportedOrDisguisedFiles_Are415(string name, string type, string content)
    {
        var response = await Upload(As(_member), name, type, Encoding.UTF8.GetBytes(content));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("unsupported-file-type");
        problem.GetProperty("allowed").EnumerateArray().Select(a => a.GetString()).Should().Contain("image/png").And.NotContain("image/svg+xml");
        _files.Files.Should().BeEmpty();
    }

    [Theory]
    [InlineData("page.html", "text/plain", "<html><script>alert(1)</script></html>", "page.html.txt", "text/plain")]
    [InlineData("drawing.svg", "text/plain", "<svg onload=alert(1)/>", "drawing.svg.txt", "text/plain")]
    [InlineData("run.bat", "text/plain", "del /q *", "run.bat.txt", "text/plain")]
    public async Task TextClaimedAsText_IsSavedAsText_WhateverItsName(string name, string claimed, string content, string storedName, string type)
    {
        var response = await Upload(As(_member), name, claimed, Encoding.UTF8.GetBytes(content));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var file = await response.Content.ReadFromJsonAsync<JsonElement>();
        file.GetProperty("name").GetString().Should().Be(storedName);
        file.GetProperty("contentType").GetString().Should().Be(type);
        var download = await As(_member).GetAsync(file.GetProperty("url").GetString());
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        download.Content.Headers.ContentDisposition.FileNameStar.Should().Be(storedName);
    }

    [Fact]
    public async Task APngWithHtmlAppended_IsSavedAsAPng()
    {
        var response = await Upload(As(_member), "x.html", "text/html", [.. Png, .. "<script>alert(1)</script>"u8.ToArray()]);

        var file = await response.Content.ReadFromJsonAsync<JsonElement>();
        file.GetProperty("name").GetString().Should().Be("x.png");
        file.GetProperty("contentType").GetString().Should().Be("image/png");
    }

    [Fact]
    public async Task ABidiOverride_IsStrippedFromTheName()
    {
        var response = await Upload(As(_member), "invoice\u202Egnp.exe", "image/png", Png);

        var file = await response.Content.ReadFromJsonAsync<JsonElement>();
        file.GetProperty("name").GetString().Should().Be("invoicegnp.png");
        var download = await As(_member).GetAsync(file.GetProperty("url").GetString());
        download.Content.Headers.ContentDisposition!.ToString().Should().NotContain("\u202E").And.NotContain("%E2%80%AE");
    }

    [Fact]
    public async Task AnObjectWhoseRowCantBeSaved_IsDeleted()
    {
        var failing = new FailingFileRepository();
        await using var factory = Factory(new() { ["Storage:Provider"] = "s3", ["Storage:S3:Bucket"] = "b" },
            services => services.AddSingleton<IDocumentFileRepository>(failing));
        factory.Users.Users.Add(_member);
        var team = factory.Workspaces.AddTeam("Acme", _member.Id);
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"));

        var response = await Upload(client, "a.png", "image/png", Png, slug: team.Slug);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _objects.Objects.Should().BeEmpty();
        _objects.Deleted.Should().ContainSingle().Which.Should().StartWith($"files/{team.Id}/");
    }

    [Fact]
    public async Task AnUploadPastTheWorkspacesStorage_Is402_AndOtherWorkspacesAreUnaffected()
    {
        await using var factory = Factory([]);
        factory.Users.Users.Add(_member);
        var full = factory.Workspaces.AddTeam("Full", _member.Id, TestWorkspaces.Limited("storage_mb", 1));
        var other = factory.Workspaces.AddTeam("Other", _member.Id);
        _files.Files.Add(new DocumentFile(full.Id, null, "big.pdf", "application/pdf", 1024 * 1024 - 8, _member.Id));
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"));

        var refused = await Upload(client, "a.png", "image/png", Png, slug: full.Slug);

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("type").GetString(), problem.GetProperty("limit").GetString(), problem.GetProperty("max").GetInt32())
            .Should().Be(("limit-reached", "storage_mb", 1));
        problem.GetProperty("detail").GetString().Should().StartWith("This doesn't fit in the workspace's 1 MB of file storage.");
        problem.GetProperty("links").TryGetProperty("upgrade", out _).Should().BeTrue();
        _files.Files.Should().ContainSingle("nothing is stored past the limit");
        (await Upload(client, "a.png", "image/png", Png, slug: other.Slug)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task AViewersUpload_IsRefused_BeforeItsBodyIsRead()
    {
        // Over the cap: a 413 would mean the body was read before the role check.
        (await Upload(As(_viewer), "big.png", "image/png", [.. Png, .. new byte[100_000]])).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Import(As(_viewer), "big.md", "text/markdown", new byte[3 * 1024 * 1024], _roadmap.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AStreamedBodyOverTheCap_Is413()
    {
        // No Content-Length: the limit applies while the form streams in.
        var form = new MultipartFormDataContent();
        var file = new StreamContent(new NonSeekableStream([.. Png, .. new byte[200_000]]));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(file, "file", "big.png");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workspaces/{_acme.Slug}/files") { Content = new ChunkedContent(form) };

        var response = await As(_member).SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("file-too-large");
        _files.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task AFormWithTooManyFields_Is400_Not413()
    {
        var form = new MultipartFormDataContent();
        for (var i = 0; i < 40; i++)
            form.Add(new StringContent("x"), $"field{i}");
        form.Add(new ByteArrayContent(Png), "file", "a.png");

        (await As(_member).PostAsync($"/api/workspaces/{_acme.Slug}/files", form)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Uploads_AreRateLimitedPerUser()
    {
        var member = As(_member);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++)
            statuses.Add((await Upload(member, $"{i}.png", "image/png", Png)).StatusCode);

        statuses.Take(60).Should().OnlyContain(s => s == HttpStatusCode.Created);
        statuses[60].Should().Be(HttpStatusCode.TooManyRequests);
        var limited = await Upload(member, "late.png", "image/png", Png);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await limited.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("rate-limited");
        problem.GetProperty("retryAfter").GetInt32().Should().BeInRange(1, 60);
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeInRange(1, 60);
        (await Upload(As(_viewer), "v.png", "image/png", Png)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "another user has their own window");
    }

    [Fact]
    public async Task AFileOverTheCap_Is413_WithTheCap()
    {
        var response = await Upload(As(_member), "big.png", "image/png", [.. Png, .. new byte[5000]]);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("file-too-large");
        problem.GetProperty("max").GetInt64().Should().Be(4096);
        _files.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task Uploads_CheckRoleDocumentAndForm()
    {
        (await Upload(As(_viewer), "a.png", "image/png", Png)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Upload(As(_member), "a.png", "image/png", Png, documentId: _elsewhere.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Upload(As(_outsider), "a.png", "image/png", Png)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Upload(As(_member), "empty.png", "image/png", [])).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).PostAsJsonAsync($"/api/workspaces/{_acme.Slug}/files", new { file = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _brief.MoveToTrash(DateTime.UtcNow);
        (await Upload(As(_member), "a.png", "image/png", Png, documentId: _brief.Id)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _files.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task AFileOfAnotherWorkspace_IsNotFound()
    {
        var theirs = new DocumentFile(_other.Id, null, "secret.png", "image/png", Png.Length, _outsider.Id);
        theirs.StoreInRow(Png);
        _files.Files.Add(theirs);

        (await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/files/{theirs.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).GetAsync($"/api/workspaces/{_other.Slug}/files/{theirs.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/files/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WithS3_TheBytesGoToTheObjectStore_AndComeBack()
    {
        await using var factory = Factory(new()
        {
            ["Storage:Provider"] = "s3",
            ["Storage:S3:Bucket"] = "arxtic-files"
        });
        factory.Users.Users.Add(_member);
        var team = factory.Workspaces.AddTeam("S3 team", _member.Id);
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"));

        var response = await Upload(client, "chart.png", "image/png", Png, slug: team.Slug);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var stored = _files.Files.Single();
        stored.Bytes.Should().BeNull();
        stored.StorageKey.Should().Be($"files/{team.Id}/{stored.Id}");
        _objects.Objects[stored.StorageKey!].Content.Should().Equal(Png);
        _objects.Objects[stored.StorageKey!].ContentType.Should().Be("image/png");
        (await (await client.GetAsync($"/api/workspaces/{team.Slug}/files/{stored.Id}")).Content.ReadAsByteArrayAsync()).Should().Equal(Png);

        _objects.Failure = true;
        var failed = await client.GetAsync($"/api/workspaces/{team.Slug}/files/{stored.Id}");
        failed.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await failed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("storage-unavailable");
        (await Upload(client, "b.png", "image/png", Png, slug: team.Slug)).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _files.Files.Should().ContainSingle("a file the store refused isn't recorded");
    }

    [Fact]
    public async Task DeletingADocumentForGood_DeletesItsStoredObjects()
    {
        var file = new DocumentFile(_acme.Id, _brief.Id, "chart.png", "image/png", Png.Length, _member.Id);
        file.StoreAt($"files/{_acme.Id}/{file.Id}");
        _files.Files.Add(file);
        await using var factory = Factory(new() { ["Storage:Provider"] = "s3", ["Storage:S3:Bucket"] = "b" });
        factory.Users.Users.Add(_member);
        var team = factory.Workspaces.AddTeam("Acme", _member.Id);
        var document = new Document(team.Id, _roadmap.Id, "Doomed", _member.Id);
        _documents.Documents.Add(document);
        var stored = new DocumentFile(team.Id, document.Id, "x.png", "image/png", Png.Length, _member.Id);
        stored.StoreAt($"files/{team.Id}/{stored.Id}");
        _files.Files.Add(stored);
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"));

        (await client.DeleteAsync($"/api/workspaces/{team.Slug}/documents/{document.Id}")).EnsureSuccessStatusCode();
        var url = $"/api/workspaces/{team.Slug}/documents/{document.Id}";
        _objects.Failure = true;
        (await client.DeleteAsync(url + "?permanent=true")).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _documents.Documents.Should().Contain(document);
        _files.Files.Should().Contain(stored);
        (await client.PostAsync(url + "/restore-from-trash", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _objects.Failure = false;
        (await client.DeleteAsync(url + "?permanent=true")).EnsureSuccessStatusCode();

        _objects.Deleted.Should().Equal(stored.StorageKey);
    }

    [Fact]
    public async Task Purge_KeepsStorageKeysIfTheStoreIsNoLongerConfigured()
    {
        await using var factory = Factory(new(), services =>
        {
            services.RemoveAll<IObjectStore>();
            services.AddStorage(new ConfigurationBuilder().Build());
        });
        factory.Users.Users.Add(_member);
        var team = factory.Workspaces.AddTeam("Acme", _member.Id);
        var document = new Document(team.Id, _roadmap.Id, "Doomed", _member.Id);
        document.MoveToTrash(DateTime.UtcNow);
        _documents.Documents.Add(document);
        var stored = new DocumentFile(team.Id, document.Id, "x.png", "image/png", Png.Length, _member.Id);
        stored.StoreAt($"files/{team.Id}/{stored.Id}");
        _files.Files.Add(stored);
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(_member.Sub, name: "Max"));
        var url = $"/api/workspaces/{team.Slug}/documents/{document.Id}";

        (await client.DeleteAsync(url + "?permanent=true")).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _documents.Documents.Should().Contain(document);
        _files.Files.Should().Contain(stored);
        (await client.PostAsync(url + "/restore-from-trash", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // ---- Import and export ----

    [Theory]
    [InlineData("Competitor brief.md", "text/markdown", CollabFormat.Markdown, "Competitor brief")]
    [InlineData("notes.txt", "text/plain", CollabFormat.Markdown, "notes")]
    [InlineData("Page.HTML", "text/html", CollabFormat.Html, "Page")]
    [InlineData("export", "text/html; charset=utf-8", CollabFormat.Html, "export")]
    public async Task Import_ConvertsThroughTheCollabService_AndCreatesTheDocument(string name, string type, CollabFormat format, string title)
    {
        var response = await Import(As(_member), name, type, "﻿# Hello\n\nWorld"u8.ToArray(), _roadmap.Id);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        document.GetProperty("title").GetString().Should().Be(title);
        document.GetProperty("projectId").GetGuid().Should().Be(_roadmap.Id);
        var id = document.GetProperty("id").GetGuid();
        _collab.Imports.Should().Equal((format, "# Hello\n\nWorld"));
        _collab.Calls.Should().Equal($"import {format}", $"create {id} Import");
        _collab.Created[id]!.Json!.Value.GetProperty("type").GetString().Should().Be("doc");
    }

    [Fact]
    public async Task Import_RefusesWhatItCantUse_AndCreatesNothing()
    {
        var member = As(_member);

        var tooBig = await Import(member, "big.md", "text/markdown", new byte[2 * 1024 * 1024 + 1], _roadmap.Id);
        tooBig.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await tooBig.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("max").GetInt64().Should().Be(2 * 1024 * 1024);
        (await Import(member, "report.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [1, 2, 3], _roadmap.Id))
            .StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var latin1 = await Import(member, "old.md", "text/markdown", [0x63, 0x61, 0x66, 0xE9], _roadmap.Id);
        latin1.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await latin1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("invalid-content");
        (await Import(member, "a.md", "text/markdown", "x"u8.ToArray(), _otherProject.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Import(member, "a.md", "text/markdown", "x"u8.ToArray(), null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Import(As(_viewer), "a.md", "text/markdown", "x"u8.ToArray(), _roadmap.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        _collab.Failure = new CollabRequestException(CollabErrorKind.InvalidRequest, 422, "HTML nests too deeply");
        var refused = await Import(member, "deep.html", "text/html", "<div>"u8.ToArray(), _roadmap.Id);
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString().Should().Contain("nests too deeply");

        _documents.Documents.Select(d => d.Id).Should().BeEquivalentTo([_brief.Id, _elsewhere.Id]);
    }

    [Fact]
    public async Task Import_TooLargeToConvert_Is413_AndCreatesNothing()
    {
        _collab.Failure = new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "More than 20000 blocks.", 20000);

        var response = await Import(As(_member), "huge.md", "text/markdown", "# Huge"u8.ToArray(), _roadmap.Id);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("too-large-to-convert");
        problem.GetProperty("max").GetInt64().Should().Be(20000);
        problem.GetProperty("detail").GetString().Should().Contain("too big to convert");
        _documents.Documents.Select(d => d.Id).Should().BeEquivalentTo([_brief.Id, _elsewhere.Id]);
    }

    [Fact]
    public async Task Create_TooLargeToConvert_Is413_AndRemovesTheRow()
    {
        _collab.Failure = new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "Out of memory");

        var response = await As(_member).PostAsJsonAsync($"/api/workspaces/{_acme.Slug}/documents",
            new { projectId = _roadmap.Id, title = "Huge", content = new { markdown = "# Huge" } });

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("too-large-to-convert");
        problem.TryGetProperty("max", out _).Should().BeFalse("the collab service gave no limit");
        _documents.Documents.Select(d => d.Id).Should().BeEquivalentTo([_brief.Id, _elsewhere.Id]);
    }

    [Theory]
    [InlineData("md", "text/markdown", ".md", "## Pricing")]
    [InlineData("html", "text/html", ".html", "<h2>Pricing</h2>")]
    [InlineData(null, "text/markdown", ".md", "## Pricing")]
    public async Task Export_IsAnAttachment_NamedAfterTheDocument(string? format, string mediaType, string extension, string start)
    {
        var response = await As(_viewer).GetAsync(Url(_brief.Id, "/export") + (format is null ? "" : $"?format={format}"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().StartWith(start);
        response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
        response.Content.Headers.ContentType.CharSet.Should().Be("utf-8");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("Pricing brief" + extension);
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("sandbox");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        // In HTML, images come back marked and get signed URLs (C22); Markdown has none.
        if (format == "html")
            _collab.ExportFileUrls.Should().ContainSingle().Which.Should().MatchRegex("^https://arxtic-export\\.invalid/[0-9a-f]{32}/\\{id\\}$");
        else
            _collab.ExportFileUrls.Should().Equal([null]);
    }

    [Fact]
    public async Task Export_ChecksTheFormatAndWorkspace_AndMapsCollabRefusals()
    {
        (await As(_member).GetAsync(Url(_brief.Id, "/export") + "?format=pdf")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_outsider).GetAsync(Url(_brief.Id, "/export", _other.Slug))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await As(_member).GetAsync(Url(_elsewhere.Id, "/export"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        _collab.Failure = new CollabRequestException(CollabErrorKind.NotFound, 404, "no state");
        var missing = await As(_member).GetAsync(Url(_brief.Id, "/export"));
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("content-not-found");
    }

    [Fact]
    public async Task Exports_AreLimitedPerUser()
    {
        var viewer = As(_viewer);
        for (var i = 0; i < 10; i++)
            (await viewer.GetAsync(Url(_brief.Id, "/export"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var limited = await viewer.GetAsync(Url(_brief.Id, "/export"));

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await limited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("rate-limited");
        limited.Headers.RetryAfter.Should().NotBeNull();
        _collab.ExportFileUrls.Should().HaveCount(10, "the limited request never reached the collab service");
        (await As(_member).GetAsync(Url(_brief.Id, "/export"))).StatusCode.Should().Be(HttpStatusCode.OK, "each person has their own limit");
    }

    // ---- Search ----

    [Fact]
    public async Task Search_ExpensiveQueriesHaveTheirOwnSmallerBudget()
    {
        var client = As(_viewer);
        var url = $"/api/workspaces/{_acme.Slug}/search?q=Pricing";
        for (var i = 0; i < 12; i++)
            (await client.GetAsync(url + "&related=true")).EnsureSuccessStatusCode();
        (await client.GetAsync(url + "&related=True")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await client.GetAsync(url)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Search_IsScopedToTheWorkspace_AndSnippetsHoldOnlyMarks()
    {
        _search.Results.Add(new SearchMatch(_brief.Id, _roadmap.Id, "Pricing brief",
            $"Starter <img src=x onerror=alert(1)> {SearchSnippet.Start}pricing{SearchSnippet.Stop} & more", DateTime.UtcNow));

        var hits = await As(_viewer).GetFromJsonAsync<JsonElement>($"/api/workspaces/{_acme.Slug}/search?q=Pric&projectId={_roadmap.Id}");

        var hit = hits.GetProperty("hits").EnumerateArray().Should().ContainSingle().Subject;
        hit.GetProperty("documentId").GetGuid().Should().Be(_brief.Id);
        hit.GetProperty("projectId").GetGuid().Should().Be(_roadmap.Id);
        hit.GetProperty("title").GetString().Should().Be("Pricing brief");
        hit.GetProperty("snippetHtml").GetString().Should().Be("Starter &lt;img src=x onerror=alert(1)&gt; <mark>pricing</mark> &amp; more");
        hit.TryGetProperty("updatedAt", out _).Should().BeTrue();
        _search.LastRequest!.Value.Scope.WorkspaceId.Should().Be(_acme.Id);
        _search.LastRequest.Value.Scope.ProjectId.Should().Be(_roadmap.Id);
        _search.LastRequest.Value.Terms.Words.Should().Equal("Pric");
    }

    [Fact]
    public async Task Search_NeedsAQuery_AndAMembership()
    {
        (await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/search")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_member).GetAsync($"/api/workspaces/{_acme.Slug}/search?q={new string('q', 201)}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(_outsider).GetAsync($"/api/workspaces/{_acme.Slug}/search?q=pricing")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var punctuation = await As(_member).GetFromJsonAsync<JsonElement>($"/api/workspaces/{_acme.Slug}/search?q={Uri.EscapeDataString("&|!:*'")}");
        punctuation.GetProperty("hits").GetArrayLength().Should().Be(0);
        _search.LastRequest.Should().BeNull("a query with no words never reaches the database");
    }

    private ArxticApiFactory Factory(Dictionary<string, string?> settings, Action<IServiceCollection>? more = null) =>
        new(
            settings,
            services =>
            {
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(new InMemorySourceRepository());
                services.AddSingleton<IDocumentRepository>(_documents);
                services.AddSingleton<Arxtic.Domain.Documents.IDocumentSharingRepository>(new InMemoryDocumentSharingRepository());
                services.AddSingleton<IDocumentVersionRepository>(_versions);
                services.AddSingleton<IDocumentFileRepository>(_files);
                services.AddSingleton<IObjectStore>(_objects);
                services.AddSingleton<IDocumentSearch>(_search);
                services.AddSingleton<ICollabClient>(_collab);
                services.AddInMemoryLiveSections();
                more?.Invoke(services);
            });

    /// <summary>A stream without a length, so the request has no Content-Length.</summary>
    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    /// <summary>Sends its inner content without a Content-Length (chunked).</summary>
    private sealed class ChunkedContent : HttpContent
    {
        private readonly HttpContent _inner;

        public ChunkedContent(HttpContent inner)
        {
            _inner = inner;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            Headers.ContentLength = null;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => _inner.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>A database that refuses every file row.</summary>
    private sealed class FailingFileRepository : IDocumentFileRepository
    {
        public Task<DocumentFile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<DocumentFile?>(null);
        public Task<IReadOnlyList<string>> ListStorageKeysByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<DocumentFileInfo>> ListInfoAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DocumentFileInfo>>([]);
        public Task<long> TotalBytesAsync(Guid workspaceId, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task AddAsync(DocumentFile file, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => throw new IOException("database down");
    }

    private HttpClient As(User user) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(user.Sub, name: user.Name));

    private string Url(Guid id, string suffix = "", string? slug = null) => $"/api/workspaces/{slug ?? _acme.Slug}/documents/{id}{suffix}";

    private Task<HttpResponseMessage> Upload(HttpClient client, string name, string type, byte[] content, Guid? documentId = null, string? slug = null)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        form.Add(file, "file", name);
        if (documentId is not null)
            form.Add(new StringContent(documentId.ToString()!), "documentId");
        return client.PostAsync($"/api/workspaces/{slug ?? _acme.Slug}/files", form);
    }

    private Task<HttpResponseMessage> Import(HttpClient client, string name, string type, byte[] content, Guid? projectId)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        form.Add(file, "file", name);
        if (projectId is not null)
            form.Add(new StringContent(projectId.ToString()!), "projectId");
        return client.PostAsync($"/api/workspaces/{_acme.Slug}/documents/import", form);
    }
}
