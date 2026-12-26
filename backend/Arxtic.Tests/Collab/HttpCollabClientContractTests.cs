using System.Net;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Infrastructure.Collab;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Collab;

/// <summary>
/// <see cref="HttpCollabClient"/> against a fake collab service on a real port: every CONTRACTS C7 route with its
/// method, path, bearer secret and camelCase body, the responses it reads, and how errors map to
/// <see cref="CollabRequestException"/> and 502 <see cref="CollabUnavailableException"/>.
/// </summary>
public sealed class HttpCollabClientContractTests : IAsyncLifetime
{
    private const string Secret = "internal-secret-for-the-contract-test-0123";
    private static readonly Guid Document = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Section = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid Suggestion = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid User = Guid.Parse("66666666-6666-4666-8666-666666666666");

    private FakeCollabServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeCollabServer.StartAsync(Secret);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task CreateDocument_PostsTheContentAndReason_AndReadsTheProjection()
    {
        var projection = await Client().CreateDocumentAsync(Document, CollabContent.FromMarkdown("## Pricing"), CollabCreateReason.Created);

        var request = Single("POST", "/internal/documents");
        request.Authorization.Should().Be($"Bearer {Secret}");
        request.ContentType.Should().StartWith("application/json");
        Json(request).Should().Be($$"""{"documentId":"{{Document}}","content":{"markdown":"## Pricing"},"reason":"Created"}""");
        projection.StateHash.Should().Be("abc123");
        projection.Outline.Should().ContainSingle().Which.Text.Should().Be("Pricing");
        projection.Blocks.Should().ContainSingle().Which.SectionId.Should().BeNull();
    }

    [Fact]
    public async Task CreateDocument_WithoutContent_SendsNull_AndImportSendsJson()
    {
        await Client().CreateDocumentAsync(Document, null, CollabCreateReason.Created);
        using var json = JsonDocument.Parse("""{"type":"doc"}""");
        await Client().CreateDocumentAsync(Document, CollabContent.FromJson(json.RootElement), CollabCreateReason.Import);

        var requests = _server.Requests.ToList();
        Json(requests[0]).Should().Be($$"""{"documentId":"{{Document}}","content":null,"reason":"Created"}""");
        Json(requests[1]).Should().Be($$$"""{"documentId":"{{{Document}}}","content":{"json":{"type":"doc"}},"reason":"Import"}""");
    }

    [Fact]
    public async Task GetProjection_GetsIt()
    {
        var projection = await Client().GetProjectionAsync(Document);

        Single("GET", $"/internal/documents/{Document}/projection").Body.Should().BeNull();
        projection.WordCount.Should().Be(1);
    }

    [Fact]
    public async Task Patch_SendsTheEditsWithTheirBaseHashes_AndReadsAppliedConflictsAndVersions()
    {
        var result = await Client().PatchAsync(Document, new CollabPatchRequest(Section, Suggestion, CollabPatchMode.Suggest,
        [
            new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2"),
            new CollabPatchEdit("delete", "p3", null, "c3d4"),
            new CollabPatchEdit("insert_after", "p3", "- Team $40")
        ]));

        Json(Single("POST", $"/internal/documents/{Document}/patch")).Should().Be($$"""
            {"sectionId":"{{Section}}","suggestionId":"{{Suggestion}}","mode":"suggest","edits":[{"op":"replace","block":"p2","markdown":"Starter $15","baseHash":"a1b2"},{"op":"delete","block":"p3","baseHash":"c3d4"},{"op":"insert_after","block":"p3","markdown":"- Team $40"}]}
            """);
        result.Applied.Should().Equal(0, 2);
        result.Conflicts.Should().Equal(new CollabPatchConflict(1, CollabConflictReasons.HashMismatch));
        result.Versions.Should().Be(new CollabVersionPair(new CollabVersionRef(FakeCollabServer.BeforeVersion, 4), new CollabVersionRef(FakeCollabServer.AfterVersion, 5)));
        result.Projection.StateHash.Should().Be("abc123");
    }

    [Fact]
    public async Task Patch_InDirectMode_SendsDirect()
    {
        await Client().PatchAsync(Document, new CollabPatchRequest(Section, Suggestion, CollabPatchMode.Direct,
            [new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2")], MaxDeletionShare: 0.4));

        Json(Single("POST", $"/internal/documents/{Document}/patch")).Should().Be($$"""
            {"sectionId":"{{Section}}","suggestionId":"{{Suggestion}}","mode":"direct","edits":[{"op":"replace","block":"p2","markdown":"Starter $15","baseHash":"a1b2"}],"maxDeletionShare":0.4}
            """);
    }

    // ---- Document scope (CONTRACTS C7) ----

    [Fact]
    public async Task Patch_InDocumentScope_SendsANullSectionId_AndNoSupersede()
    {
        await Client().PatchAsync(Document, new CollabPatchRequest(null, Suggestion, CollabPatchMode.Suggest,
            [new CollabPatchEdit("insert_after", "p2", "New block")]));

        Json(Single("POST", $"/internal/documents/{Document}/patch")).Should().Be($$"""
            {"sectionId":null,"suggestionId":"{{Suggestion}}","mode":"suggest","edits":[{"op":"insert_after","block":"p2","markdown":"New block"}]}
            """);
    }

    [Fact]
    public async Task Patch_InDocumentScope_NeverSupersedes()
    {
        var act = () => Client().PatchAsync(Document, new CollabPatchRequest(null, Suggestion, CollabPatchMode.Suggest,
            [new CollabPatchEdit("insert_after", "p2", "New block")]) { SupersedeIds = [] });

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("supersedeIds");
        _server.Requests.Should().BeEmpty("the collab service refuses supersedeIds without a section");
    }

    [Theory]
    [InlineData("replace", "Starter $15", null, "needs the block's base hash")]
    [InlineData("delete", null, " ", "needs the block's base hash")]
    [InlineData("insert_before", null, null, "needs Markdown")]
    [InlineData("rewrite", "x", "h", "unknown op")]
    public async Task Patch_RefusesAnInvalidEdit_WithoutSendingIt(string op, string? markdown, string? baseHash, string error)
    {
        var request = new CollabPatchRequest(Section, Suggestion, CollabPatchMode.Direct,
            [new CollabPatchEdit("insert_after", "p1", "ok"), new CollabPatchEdit(op, "p2", markdown, baseHash)], MaxDeletionShare: 0.4);

        await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<RuleException>()
            .WithMessage($"Edit 1: *{error}*");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveSuggestion_SendsTheActionBlocksAndUser()
    {
        var result = await Client().ResolveSuggestionAsync(Document, Suggestion, new CollabResolveRequest(CollabResolveAction.Accept, ["p2"], User));
        await Client().ResolveSuggestionAsync(Document, Suggestion, new CollabResolveRequest(CollabResolveAction.Reject, ["p2", "p3"], User));

        var requests = _server.Requests.ToList();
        requests[0].Path.Should().Be($"/internal/documents/{Document}/suggestions/{Suggestion}/resolve");
        Json(requests[0]).Should().Be($$"""{"action":"accept","blocks":["p2"],"userId":"{{User}}"}""");
        Json(requests[1]).Should().Be($$"""{"action":"reject","blocks":["p2","p3"],"userId":"{{User}}"}""");
        result.RemainingBlocks.Should().Equal("p3");
        result.Versions.Should().BeNull();
    }

    [Fact]
    public async Task UndoSuggestion_SendsTheBlocksAndUser()
    {
        var result = await Client().UndoSuggestionAsync(Document, Suggestion, ["p2"], User);

        var request = _server.Requests.Single();
        request.Path.Should().Be($"/internal/documents/{Document}/suggestions/{Suggestion}/undo");
        Json(request).Should().Be($$"""{"blocks":["p2"],"userId":"{{User}}"}""");
        result.ReopenedBlocks.Should().Equal("p2");
    }

    [Fact]
    public async Task SetValues_SendsWhatEachSectionSays()
    {
        (await Client().SetValuesAsync(Document, new Dictionary<Guid, string> { [Section] = "$49" })).Should().Be(2);

        var request = _server.Requests.Single();
        request.Path.Should().Be($"/internal/documents/{Document}/values");
        Json(request).Should().Be($$$"""{"values":{"{{{Section}}}":"$49"}}""");
    }

    [Fact]
    public async Task AddLiveSection_SendsOnlyThePlacementGiven()
    {
        await Client().AddLiveSectionAsync(Document, new CollabLiveSectionRequest(Section, ["p1", "p2"], null, null));
        await Client().AddLiveSectionAsync(Document, new CollabLiveSectionRequest(Section, null, "h1", "- item"));

        var requests = _server.Requests.ToList();
        requests[0].Path.Should().Be($"/internal/documents/{Document}/live-sections");
        Json(requests[0]).Should().Be($$"""{"sectionId":"{{Section}}","wrapBlocks":["p1","p2"]}""");
        Json(requests[1]).Should().Be($$"""{"sectionId":"{{Section}}","afterBlock":"h1","markdown":"- item"}""");
    }

    [Fact]
    public async Task NameVersion_AndRestore()
    {
        var named = await Client().NameVersionAsync(Document, "Before launch", User);
        var restored = await Client().RestoreAsync(Document, FakeCollabServer.BeforeVersion, User);
        await Client().MakeReportAsync(Document, "Report of 21 December 2026");

        var requests = _server.Requests.ToList();
        requests[0].Path.Should().Be($"/internal/documents/{Document}/versions");
        Json(requests[0]).Should().Be($$"""{"reason":"Named","name":"Before launch","userId":"{{User}}"}""");
        named.Should().Be(new CollabVersionRef(FakeCollabServer.AfterVersion, 7));
        requests[1].Path.Should().Be($"/internal/documents/{Document}/restore");
        Json(requests[1]).Should().Be($$"""{"versionId":"{{FakeCollabServer.BeforeVersion}}","userId":"{{User}}"}""");
        restored.Version.Number.Should().Be(8);
        requests[2].Path.Should().Be(requests[0].Path);
        Json(requests[2]).Should().Be("""{"reason":"Report","name":"Report of 21 December 2026"}""");
        restored.Projection.StateHash.Should().Be("abc123");
    }

    [Fact]
    public async Task Export_ReturnsTheFile()
    {
        var markdown = await Client().ExportAsync(Document, CollabFormat.Markdown);
        var html = await Client().ExportAsync(Document, CollabFormat.Html);

        _server.Requests.Select(r => (r.Method, r.Path, r.Query)).Should().Equal(
            ("GET", $"/internal/documents/{Document}/export", "?format=md"),
            ("GET", $"/internal/documents/{Document}/export", "?format=html"));
        System.Text.Encoding.UTF8.GetString(markdown.Content).Should().Be("## Pricing\n");
        markdown.ContentType.Should().StartWith("text/markdown");
        html.ContentType.Should().StartWith("text/html");
    }

    [Fact]
    public async Task HtmlExport_SendsTheFileUrlTemplate_AndMarkdownDoesnt()
    {
        const string template = "https://arxtic.example.org/api/workspaces/acme/files/{id}";

        await Client().ExportAsync(Document, CollabFormat.Html, template);
        await Client().ExportAsync(Document, CollabFormat.Markdown, template);
        await Client().ExportAsync(Document, CollabFormat.Html);

        var requests = _server.Requests.ToList();
        requests[0].Query.Should().Be("?format=html&fileUrl=https%3A%2F%2Farxtic.example.org%2Fapi%2Fworkspaces%2Facme%2Ffiles%2F%7Bid%7D");
        System.Web.HttpUtility.ParseQueryString(requests[0].Query)["fileUrl"].Should().Be(template, "the collab service reads {id} back");
        requests[1].Query.Should().Be("?format=md");
        requests[2].Query.Should().Be("?format=html");
    }

    [Fact]
    public async Task AProjectionWithBadIds_StillReads()
    {
        using var json = JsonDocument.Parse(Arxtic.Tests.Documents.ProjectionTests.BadIds);
        _server.Projection = json.RootElement.Clone();

        var projection = await Client().CreateDocumentAsync(Document, null, CollabCreateReason.Created);

        projection.Sections.Should().ContainSingle();
        projection.Skipped.Should().HaveCount(8);
    }

    [Fact]
    public async Task Import_SendsFormatAndContent_AndReturnsTheJson()
    {
        var json = await Client().ImportAsync(CollabFormat.Html, "<p>Hi</p>");

        Json(Single("POST", "/internal/import")).Should().Be("""{"format":"html","content":"<p>Hi</p>"}""");
        json.GetProperty("type").GetString().Should().Be("doc");
    }

    [Fact]
    public async Task ADocumentNestedAsDeepAsDocCoreAllows_IsSentAndRead()
    {
        // 64 levels (doc-core's MAX_DEPTH), each an object and its content array: about 130 JSON levels.
        var deep = DeepDocument(64);
        using var parsed = JsonDocument.Parse(deep, new JsonDocumentOptions { MaxDepth = 1024 });
        await Client().CreateDocumentAsync(Document, CollabContent.FromJson(parsed.RootElement), CollabCreateReason.Import);
        Depth(Single("POST", "/internal/documents").Body!.Value.GetProperty("content").GetProperty("json")).Should().Be(Depth(parsed.RootElement));

        _server.Answer = context =>
        {
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(context.Request.Path.Value!.EndsWith("/import", StringComparison.Ordinal)
                ? "{\"json\":" + deep + "}"
                : "{\"render\":{\"content\":" + deep + ",\"renderHash\":\"h1\"}}");
        };
        Depth(await Client().ImportAsync(CollabFormat.Markdown, "> > > deep")).Should().Be(Depth(parsed.RootElement));
        Depth((await Client().RenderPublicAsync(Document)).Content).Should().Be(Depth(parsed.RootElement));

        // The API answers with it too (a public page's render, a version's content).
        await using var api = new Arxtic.Tests.TestSupport.ArxticApiFactory();
        var http = api.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        JsonSerializer.Serialize(new { content = parsed.RootElement }, http).Should().Contain("\"text\":\"Deep\"");
    }

    /// <summary><c>{"type":"doc","content":[{"type":"blockquote","content":[…{"type":"paragraph"}]}]}</c>, <paramref name="levels"/> nodes deep.</summary>
    private static string DeepDocument(int levels)
    {
        var json = "{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"Deep\"}]}";
        for (var i = 2; i < levels; i++)
            json = "{\"type\":\"blockquote\",\"content\":[" + json + "]}";
        return "{\"type\":\"doc\",\"content\":[" + json + "]}";
    }

    private static int Depth(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => 1 + element.EnumerateObject().Select(p => Depth(p.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => 1 + element.EnumerateArray().Select(Depth).DefaultIfEmpty(0).Max(),
        _ => 0
    };

    // ---- DOCX (C7, C24) ----

    [Fact]
    public async Task DocxImport_SendsTheFileInBase64_AndReadsTheImagesAndWarnings()
    {
        _server.Answer = context => Results.Json(new
        {
            json = new { type = "doc", content = new[] { new { type = "image", attrs = new { fileId = "arxtic-import:0" } } } },
            images = new[] { new { @ref = "arxtic-import:0", contentType = "image/png", data = Convert.ToBase64String([1, 2, 3]) } },
            warnings = new[] { "An image in EMF was left out." }
        }).ExecuteAsync(context);

        var result = await Client().ImportDocxAsync([0x50, 0x4B, 3, 4]);

        Json(Single("POST", "/internal/import")).Should().Be("""{"format":"docx","content":"UEsDBA=="}""");
        result.Json.GetProperty("content")[0].GetProperty("attrs").GetProperty("fileId").GetString().Should().Be("arxtic-import:0");
        result.Images.Should().ContainSingle().Which.Should().BeEquivalentTo(new CollabImportedImage("arxtic-import:0", "image/png", [1, 2, 3]));
        result.Warnings.Should().Equal("An image in EMF was left out.");
    }

    [Fact]
    public async Task DocxExport_PostsTheImagesByFileId_AndReturnsTheBytes()
    {
        _server.Answer = context =>
        {
            context.Response.ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            return context.Response.Body.WriteAsync(new byte[] { 0x50, 0x4B, 3, 4, 9 }).AsTask();
        };
        var image = Guid.Parse("77777777-7777-4777-8777-777777777777");

        var bytes = await Client().ExportDocxAsync(Document, new Dictionary<Guid, CollabExportImage> { [image] = new("image/png", [1, 2, 3]) });

        bytes.Should().Equal(0x50, 0x4B, 3, 4, 9);
        Json(Single("POST", $"/internal/documents/{Document}/export")).Should().Be(
            $$$$"""{"format":"docx","images":{"{{{{image}}}}":{"contentType":"image/png","data":"AQID"}}}""");
    }

    [Fact]
    public async Task DocxRefusals_MapLikeTheOthers_AndTheTextRoutesRefuseDocx()
    {
        _server.Answer = context => FakeCollabServer.Problem(context, 413, "too-large-to-convert", "The file has more than 1000 parts: 1001.");

        var refused = await FluentActions.Awaiting(() => Client().ImportDocxAsync([1])).Should().ThrowAsync<CollabRequestException>();
        refused.Which.Kind.Should().Be(CollabErrorKind.TooLargeToConvert);
        await FluentActions.Awaiting(() => Client().ImportAsync(CollabFormat.Docx, "x")).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => Client().ExportAsync(Document, CollabFormat.Docx)).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Disconnect_AndDelete()
    {
        var changedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_793_946_993_354);
        await Client().DisconnectAsync(Document, User);
        await Client().DisconnectAsync(Document);
        await Client().DeleteDocumentAsync(Document);
        await Client().DisconnectAsync(Document, issuedBefore: changedAt);

        var requests = _server.Requests.ToList();
        requests[0].Path.Should().Be($"/internal/documents/{Document}/disconnect");
        Json(requests[0]).Should().Be($$"""{"userId":"{{User}}"}""");
        Json(requests[1]).Should().Be("{}");
        (requests[2].Method, requests[2].Path).Should().Be(("DELETE", $"/internal/documents/{Document}"));
        Json(requests[3]).Should().Be("""{"issuedBefore":1793946993354}""", "milliseconds on this server's clock");
    }

    [Fact]
    public async Task DisconnectWorkspaceUser_PostsTheUser()
    {
        var workspace = Guid.Parse("77777777-7777-4777-8777-777777777777");

        await Client().DisconnectWorkspaceUserAsync(workspace, User, DateTimeOffset.FromUnixTimeMilliseconds(1_793_946_993_354));

        var request = Single("POST", $"/internal/workspaces/{workspace}/disconnect");
        request.Authorization.Should().Be($"Bearer {Secret}");
        Json(request).Should().Be($$"""{"userId":"{{User}}","issuedBefore":1793946993354}""");
    }

    [Fact]
    public async Task DisconnectUsers_PostsTheUsersAndTheMillisecondCutoff()
    {
        var other = Guid.Parse("88888888-8888-4888-8888-888888888888");

        await Client().DisconnectUsersAsync(Document, [User, other, User], DateTimeOffset.FromUnixTimeMilliseconds(1_793_946_993_354));

        var request = Single("POST", $"/internal/documents/{Document}/disconnect");
        request.Authorization.Should().Be($"Bearer {Secret}");
        Json(request).Should().Be($$"""{"userIds":["{{User}}","{{other}}"],"issuedBefore":1793946993354}""", "C7, C16.7");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task DisconnectUsers_RefusesNoneOrTooMany_WithoutSending(int count)
    {
        var users = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

        await FluentActions.Invoking(() => Client().DisconnectUsersAsync(Document, users, DateTimeOffset.UtcNow))
            .Should().ThrowAsync<ArgumentException>();
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task RenderPublic_GetsThePublicView()
    {
        var render = await Client().RenderPublicAsync(Document);

        var request = Single("GET", $"/internal/documents/{Document}/render");
        request.Query.Should().Be("?view=public");
        render.RenderHash.Should().Be("hash-public");
        render.Content.GetProperty("type").GetString().Should().Be("doc");
    }

    [Fact]
    public async Task RenderPublic_WithoutARenderHash_IsUnavailable()
    {
        _server.Answer = context => Results.Json(new { render = new { content = new { type = "doc" } } }).ExecuteAsync(context);

        await FluentActions.Invoking(() => Client().RenderPublicAsync(Document)).Should().ThrowAsync<CollabUnavailableException>();
    }

    // ---- Transclusion (CONTRACTS C42.2, C42.3) ----

    [Fact]
    public async Task RenderSection_GetsTheSectionsReaderOrPublicView_AsAnArray()
    {
        _server.Answer = context => Results.Json(new
        {
            render = new { content = new[] { new { type = "paragraph" } }, renderHash = "hash-section" }
        }).ExecuteAsync(context);

        var render = await Client().RenderSectionAsync(Document, CollabRenderView.Reader, Section);

        var request = Single("GET", $"/internal/documents/{Document}/render");
        request.Query.Should().Be($"?view=reader&section={Section}");
        render.RenderHash.Should().Be("hash-section");
        render.Content.ValueKind.Should().Be(JsonValueKind.Array);
        render.Content[0].GetProperty("type").GetString().Should().Be("paragraph");

        await Client().RenderSectionAsync(Document, CollabRenderView.Public, Section);
        _server.Requests.Last().Query.Should().Be($"?view=public&section={Section}");
    }

    [Fact]
    public async Task RenderSection_SectionNotFound_HasItsOwnKind_AndAWholeDocumentIsUnavailable()
    {
        _server.Answer = context => FakeCollabServer.Problem(context, 404, "section-not-found", "The document has no live section with this ID.");
        var refused = await FluentActions.Awaiting(() => Client().RenderSectionAsync(Document, CollabRenderView.Reader, Section))
            .Should().ThrowAsync<CollabRequestException>();
        (refused.Which.Kind, refused.Which.Status).Should().Be((CollabErrorKind.SectionNotFound, 404));

        // A render that isn't a section's array (a whole document) is never passed on as one.
        _server.Answer = context => Results.Json(new
        {
            render = new { content = new { type = "doc", content = new[] { new { type = "paragraph" } } }, renderHash = "hash-doc" }
        }).ExecuteAsync(context);
        await FluentActions.Awaiting(() => Client().RenderSectionAsync(Document, CollabRenderView.Reader, Section))
            .Should().ThrowAsync<CollabUnavailableException>();
    }

    [Theory]
    [InlineData(CollabFormat.Markdown, "md")]
    [InlineData(CollabFormat.Html, "html")]
    [InlineData(CollabFormat.Docx, "docx")]
    public async Task ExportWithEmbeds_PostsEachEntryAsContentOrUnavailable_NeverBothOrNeither(CollabFormat format, string wire)
    {
        _server.Answer = context =>
        {
            context.Response.ContentType = "text/markdown; charset=utf-8";
            return context.Response.WriteAsync("## Pricing\n");
        };
        var shown = Guid.Parse("88888888-8888-4888-8888-888888888888");
        var hidden = Guid.Parse("99999999-9999-4999-8999-999999999999");
        var image = Guid.Parse("77777777-7777-4777-8777-777777777777");
        using var blocks = JsonDocument.Parse("""[{"type":"paragraph","content":[{"type":"text","text":"Starter is $15."}]}]""");

        var file = await Client().ExportWithEmbedsAsync(Document, new CollabExportRequest(format,
            new Dictionary<Guid, CollabEmbedContent> { [shown] = CollabEmbedContent.Of(blocks.RootElement), [hidden] = CollabEmbedContent.NotAvailable },
            new Dictionary<Guid, CollabExportImage> { [image] = new("image/png", [1, 2, 3]) },
            "/files/{id}"));

        file.Content.Should().Equal(System.Text.Encoding.UTF8.GetBytes("## Pricing\n"));
        var body = Single("POST", $"/internal/documents/{Document}/export").Body!.Value;
        body.GetProperty("format").GetString().Should().Be(wire);
        var embeds = body.GetProperty("embeds");
        embeds.GetProperty(shown.ToString()).EnumerateObject().Select(p => p.Name).Should().Equal("content");
        embeds.GetProperty(shown.ToString()).GetProperty("content")[0].GetProperty("content")[0].GetProperty("text").GetString().Should().Be("Starter is $15.");
        embeds.GetProperty(hidden.ToString()).EnumerateObject().Select(p => (p.Name, p.Value.ValueKind)).Should().Equal([("unavailable", JsonValueKind.True)]);
        // images for docx only, fileUrl for html only.
        body.TryGetProperty("images", out var images).Should().Be(format == CollabFormat.Docx);
        if (format == CollabFormat.Docx)
            Json(new FakeCollabServer.Recorded("", "", "", null, null, images)).Should().Be($$$"""{"{{{image}}}":{"contentType":"image/png","data":"AQID"}}""");
        body.TryGetProperty("fileUrl", out var fileUrl).Should().Be(format == CollabFormat.Html);
        if (format == CollabFormat.Html)
            fileUrl.GetString().Should().Be("/files/{id}");
    }

    [Fact]
    public void AnEmbedsContent_IsAnArrayOfBlocks()
    {
        using var whole = JsonDocument.Parse("""{"type":"doc"}""");
        FluentActions.Invoking(() => CollabEmbedContent.Of(whole.RootElement)).Should().Throw<RuleException>();
        CollabEmbedContent.NotAvailable.Unavailable.Should().BeTrue();
    }

    [Fact]
    public async Task ABaseUrlWithAPath_IsKept()
    {
        await Client(_server.Url + FakeCollabServer.BasePath).GetProjectionAsync(Document);

        _server.Requests.Single().Path.Should().Be($"{FakeCollabServer.BasePath}/internal/documents/{Document}/projection");
    }

    [Theory]
    [InlineData(404, "not-found", CollabErrorKind.NotFound)]
    [InlineData(400, "invalid-request", CollabErrorKind.InvalidRequest)]
    [InlineData(422, "invalid-request", CollabErrorKind.InvalidRequest)]
    [InlineData(409, "conflict", CollabErrorKind.Conflict)]
    [InlineData(404, null, CollabErrorKind.NotFound)]
    [InlineData(409, "already-applied", CollabErrorKind.AlreadyApplied)]
    [InlineData(413, "too-large-to-convert", CollabErrorKind.TooLargeToConvert)]
    [InlineData(413, null, CollabErrorKind.TooLargeToConvert)]
    [InlineData(413, "invalid-request", CollabErrorKind.InvalidRequest)]
    [InlineData(404, "section-not-found", CollabErrorKind.SectionNotFound)]
    public async Task ProblemAnswers_AreCollabRequestExceptions(int status, string? type, CollabErrorKind kind)
    {
        _server.Answer = context => type is null
            ? Results.StatusCode(status).ExecuteAsync(context)
            : FakeCollabServer.Problem(context, status, type, "Block p9 doesn't exist");

        var thrown = await FluentActions.Invoking(() => Client().GetProjectionAsync(Document)).Should().ThrowAsync<CollabRequestException>();

        thrown.Which.Kind.Should().Be(kind);
        thrown.Which.Status.Should().Be(status);
        if (type is not null)
            thrown.Which.Detail.Should().Be("Block p9 doesn't exist");
    }

    [Fact]
    public async Task TooLargeToConvert_CarriesTheCollabServicesMax()
    {
        _server.Answer = context => Results.Json(
            new { type = "too-large-to-convert", title = "Too large", status = 413, detail = "More than 20000 blocks.", max = 20000 },
            statusCode: 413, contentType: "application/problem+json").ExecuteAsync(context);

        var refusal = (await FluentActions.Invoking(() => Client().ImportAsync(CollabFormat.Markdown, "# big"))
            .Should().ThrowAsync<CollabRequestException>()).Which;

        refusal.Kind.Should().Be(CollabErrorKind.TooLargeToConvert);
        refusal.Status.Should().Be(413);
        refusal.Max.Should().Be(20000);
        refusal.Detail.Should().Be("More than 20000 blocks.");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(418)]
    public async Task ServerErrors_AreCollabUnavailable(int status)
    {
        _server.Answer = context => Results.StatusCode(status).ExecuteAsync(context);

        (await FluentActions.Invoking(() => Client().DeleteDocumentAsync(Document)).Should().ThrowAsync<CollabUnavailableException>())
            .Which.Status.Should().Be(502);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(500)]
    public async Task CreateDocument_Answered5xx_IsSentOnceMore_TheSameRequest(int status)
    {
        var calls = 0;
        _server.Answer = context => Interlocked.Increment(ref calls) == 1
            ? Results.StatusCode(status).ExecuteAsync(context)
            : Results.Json(new { projection = _server.Projection }, statusCode: 201).ExecuteAsync(context);

        var projection = await Client().CreateDocumentAsync(Document, CollabContent.FromMarkdown("## Pricing"), CollabCreateReason.Created);

        projection.StateHash.Should().Be("abc123");
        var requests = _server.Requests.ToList();
        requests.Should().HaveCount(2);
        requests.Should().AllSatisfy(r => (r.Method, r.Path).Should().Be(("POST", "/internal/documents")));
        Json(requests[1]).Should().Be(Json(requests[0]), "a create sent again is the same create, documentId included");
    }

    [Fact]
    public async Task CreateDocument_NotAnsweredInTime_IsSentOnceMore()
    {
        var calls = 0;
        _server.Answer = async context =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
            else
                await Results.Json(new { projection = _server.Projection }, statusCode: 201).ExecuteAsync(context);
        };
        // Long enough for the second attempt's answer on a busy machine, short of the first's 10 s.
        var http = Http();
        http.Timeout = TimeSpan.FromSeconds(3);

        var projection = await Client(http: http).CreateDocumentAsync(Document, null, CollabCreateReason.Created);

        projection.StateHash.Should().Be("abc123");
        _server.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task CreateDocument_IsSentAgainOnlyOnce_AndNeverAfterARefusal()
    {
        _server.Answer = context => Results.StatusCode(503).ExecuteAsync(context);
        await FluentActions.Invoking(() => Client().CreateDocumentAsync(Document, null, CollabCreateReason.Created))
            .Should().ThrowAsync<CollabUnavailableException>().WithMessage("*answered 503*");
        _server.Requests.Should().HaveCount(2);

        while (_server.Requests.TryDequeue(out _)) { }
        _server.Answer = context => Results.Json(new { type = "conflict", detail = "The document already has content." }, statusCode: 409).ExecuteAsync(context);
        await FluentActions.Invoking(() => Client().CreateDocumentAsync(Document, null, CollabCreateReason.Created))
            .Should().ThrowAsync<CollabRequestException>();
        _server.Requests.Should().ContainSingle("a refusal is an answer: sending it again can't change it");
    }

    [Fact]
    public async Task CreateDocument_IsNotSentAgain_WhenTheCallerCancels()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Answer = async context =>
        {
            arrived.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
        };
        using var canceled = new CancellationTokenSource();

        var create = Client().CreateDocumentAsync(Document, null, CollabCreateReason.Created, canceled.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await canceled.CancelAsync();

        await FluentActions.Awaiting(() => create).Should().ThrowAsync<OperationCanceledException>();
        await Task.Delay(HttpCollabClient.CreateRetryPause + TimeSpan.FromSeconds(1));
        _server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task OtherCalls_AreNotSentAgain()
    {
        _server.Answer = context => Results.StatusCode(503).ExecuteAsync(context);

        await FluentActions.Invoking(() => Client().PatchAsync(Document, new CollabPatchRequest(Section, Suggestion, CollabPatchMode.Suggest,
            [new CollabPatchEdit("delete", "p3", null, "c3d4")]))).Should().ThrowAsync<CollabUnavailableException>();
        _server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task AWrongSecret_IsCollabUnavailable()
    {
        var client = Client(secret: "a-different-internal-secret-0123456789ab");

        await FluentActions.Invoking(() => client.GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>()
            .WithMessage("*refused this server's credentials*");
    }

    [Fact]
    public async Task AnUnreadableProjection_IsCollabUnavailable()
    {
        _server.Answer = context => Results.Json(new { projection = new { v = 9 } }).ExecuteAsync(context);

        await FluentActions.Invoking(() => Client().GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>();
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        _server.Answer = context => Results.Redirect($"{_server.Url}/elsewhere", permanent: false, preserveMethod: true).ExecuteAsync(context);

        await FluentActions.Invoking(() => Client().GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>();
        _server.Requests.Should().ContainSingle("the secret never goes to the redirect target");
    }

    [Fact]
    public async Task ASlowService_TimesOut()
    {
        _server.Answer = async context => await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);
        var http = Http();
        http.Timeout = TimeSpan.FromMilliseconds(300);

        await FluentActions.Invoking(() => Client(http: http).GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>()
            .WithMessage("*didn't answer in time*");
    }

    [Fact]
    public async Task AnUnreachableService_IsCollabUnavailable()
    {
        var url = _server.Url;
        await _server.DisposeAsync();

        await FluentActions.Invoking(() => Client(url).GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>()
            .WithMessage("*can't be reached*");
        _server = await FakeCollabServer.StartAsync(Secret);
    }

    [Fact]
    public async Task WithoutAUrl_NothingIsSent()
    {
        var client = new HttpCollabClient(Http(), Options.Create(new CollabOptions()), NullLogger<HttpCollabClient>.Instance);

        await FluentActions.Invoking(() => client.GetProjectionAsync(Document)).Should().ThrowAsync<CollabUnavailableException>()
            .WithMessage("*isn't configured*");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task CallerCancellation_IsNotReportedAsUnavailable()
    {
        _server.Answer = async context => await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);
        using var canceled = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await FluentActions.Invoking(() => Client().GetProjectionAsync(Document, canceled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    private HttpCollabClient Client(string? url = null, string secret = Secret, HttpClient? http = null) =>
        new(http ?? Http(), Options.Create(new CollabOptions { Url = url ?? _server.Url, InternalSecret = secret }),
            NullLogger<HttpCollabClient>.Instance);

    private static HttpClient Http()
    {
        var http = new HttpClient(HttpCollabClient.CreateHandler());
        HttpCollabClient.Configure(http);
        return http;
    }

    private FakeCollabServer.Recorded Single(string method, string path)
    {
        var request = _server.Requests.Should().ContainSingle().Subject;
        (request.Method, request.Path).Should().Be((method, path));
        return request;
    }

    private static string Json(FakeCollabServer.Recorded request) =>
        JsonSerializer.Serialize(request.Body!.Value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
