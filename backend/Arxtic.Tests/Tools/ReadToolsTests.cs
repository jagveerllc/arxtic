using System.Text.Json;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Tools;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The Read tools (CONTRACTS C26.2) through the registry, as MCP and the assistant call them: what each returns, the
/// accepted view for View level, paging and the bounds.
/// </summary>
public sealed class ReadToolsTests : IAsyncLifetime
{
    private ToolsHarness _t = null!;

    public Task InitializeAsync()
    {
        _t = new ToolsHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _t.DisposeAsync();

    [Fact]
    public async Task ListProjects_ListsTheCallersWorkspaceOnly()
    {
        var acme = await _t.CallAsync(_t.Member, "list_projects");
        Names(acme.Structured.GetProperty("projects")).Should().Equal("Roadmap");

        var other = await _t.CallAsync(_t.Caller(_t.Outsider, workspace: _t.Other), "list_projects");
        Names(other.Structured.GetProperty("projects")).Should().Equal("Elsewhere");
        other.Text.Should().Be(other.Structured.GetRawText(), "a client that reads text gets the same JSON");
    }

    [Fact]
    public async Task Search_GivesPlainTextSnippets_InTheWorkspace()
    {
        var document = await _t.DocumentAsync();
        _t.Search.Results.Add(new SearchMatch(document, _t.Live.Roadmap.Id, "Competitor brief",
            $"{SearchSnippet.Start}Starter{SearchSnippet.Stop} is <$12> & " + new string('x', 400), DateTime.UtcNow));

        var result = await _t.CallAsync(_t.Viewer, "search", new { query = "starter", limit = 5 });

        var hit = result.Structured.GetProperty("hits").EnumerateArray().Should().ContainSingle().Subject;
        hit.GetProperty("documentId").GetGuid().Should().Be(document);
        var snippet = hit.GetProperty("snippet").GetString()!;
        snippet.Should().StartWith("Starter is <$12> & x", "snippets are plain text: no <mark>, no HTML entities");
        snippet.Length.Should().Be(SearchTool.MaxSnippetLength);
        _t.Search.LastRequest!.Value.Scope.WorkspaceId.Should().Be(_t.Acme.Id);
    }

    [Fact]
    public async Task Search_EndsWithDocumentsThatSayItInOtherWords_CloseToTheClosest()
    {
        var passages = new FakePassageStore();
        await using var tools = new ToolsHarness(
            new()
            {
                ["Ai:Provider"] = "openai", ["Ai:BaseUrl"] = "http://stub-model:8080/v1",
                ["Retrieval:Enabled"] = "true", ["Retrieval:Model"] = StubEmbeddingClient.ModelName
            },
            services => services.AddSingleton<IPassageStore>(passages).AddSingleton<IEmbeddingClient>(new StubEmbeddingClient()));
        var exact = await tools.DocumentAsync();
        var close = await tools.DocumentAsync("Leaving\nCustomers may cancel within 30 days");
        var further = await tools.DocumentAsync("Office\nThe kitchen closes at noon");
        tools.Search.Results.Add(new SearchMatch(exact, tools.Live.Roadmap.Id, "Pricing", "", DateTime.UtcNow));
        passages.Nearest.AddRange([
            new PassageMatch(further, [], 0.7), new PassageMatch(exact, [], 0.8), new PassageMatch(close, [tools.Collab.BlockIds(close)[1]], 0.78)]);

        var result = await tools.CallAsync(tools.Member, "search", new { query = "get out of it" });

        var hits = result.Structured.GetProperty("hits").EnumerateArray().ToList();
        hits.Select(h => h.GetProperty("documentId").GetGuid()).Should().Equal(exact, close);
        hits[1].GetProperty("snippet").GetString().Should().Be("Customers may cancel within 30 days");
    }

    [Fact]
    public async Task ListDocuments_PagesWithACursor()
    {
        for (var i = 0; i < 3; i++)
            await _t.DocumentAsync();

        var first = await _t.CallAsync(_t.Member, "list_documents", new { limit = 2 });
        first.Structured.GetProperty("documents").GetArrayLength().Should().Be(2);
        var cursor = first.Structured.GetProperty("nextCursor").GetString();
        first.NextCursor.Should().Be(cursor).And.NotBeNull();

        var second = await _t.CallAsync(_t.Member, "list_documents", new { limit = 2, cursor });
        second.Structured.GetProperty("documents").GetArrayLength().Should().Be(1);
        second.Structured.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        var whole = await _t.CallAsync(_t.Member, "list_documents", new { limit = 3 });
        whole.Structured.GetProperty("documents").GetArrayLength().Should().Be(3);
        whole.Structured.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null, "a page that ends the list has no next one");

        await _t.RefusedAsync(_t.Member, "list_documents", new { cursor = "abc" }, ToolErrors.InvalidInput);
        var other = await _t.CallAsync(_t.Member, "list_documents", new { projectId = _t.Live.Elsewhere.Id });
        other.Structured.GetProperty("documents").GetArrayLength().Should().Be(0, "another workspace's project matches nothing");
    }

    [Fact]
    public async Task ReadDocument_GivesBlocksWithHashes_SectionsAndPendingSuggestions_AtCommentAndAbove()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document, [blocks[1], blocks[2]]);
        var suggestion = await _t.SectionSuggestionAsync(document, section, ("replace", blocks[1], "Starter is $15"), ("insert_after", blocks[2], "Team is $50"));

        var result = await _t.CallAsync(_t.Member, "read_document", new { documentId = document });

        var json = result.Structured;
        json.GetProperty("title").GetString().Should().Be("Competitor brief");
        json.GetProperty("access").GetString().Should().Be("Edit");
        var read = json.GetProperty("blocks").EnumerateArray().ToList();
        read.Select(b => b.GetProperty("id").GetString()).Should().Equal(blocks);
        read[1].GetProperty("sectionId").GetGuid().Should().Be(section);
        read[1].GetProperty("markdown").GetString().Should().Be("Starter is $12", "blocks are the accepted view");
        read[1].GetProperty("hash").GetString().Should().Be(Fakes.LiveCollabClient.Hash("Starter is $12"));
        read[1].GetProperty("pendingSuggestionIds").EnumerateArray().Select(i => i.GetGuid()).Should().Equal(suggestion);
        var sections = json.GetProperty("sections").EnumerateArray().Should().ContainSingle().Subject;
        sections.GetProperty("sectionId").GetGuid().Should().Be(section);
        sections.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).Should().Equal(blocks[1], blocks[2]);
        var pending = json.GetProperty("suggestions").EnumerateArray().Should().ContainSingle().Subject;
        pending.GetProperty("id").GetGuid().Should().Be(suggestion);
        pending.GetProperty("author").GetProperty("kind").GetString().Should().Be("Section");
        json.GetProperty("truncated").GetBoolean().Should().BeFalse();

        result.Text.Should().Contain($"<!-- block:{blocks[1]} hash:{Fakes.LiveCollabClient.Hash("Starter is $12")} -->\nStarter is $12")
            .And.Contain($"<!-- live-section:{section} -->").And.Contain("<!-- /live-section -->");
        result.Text.Should().NotContain("Team is $50", "a pending insertion isn't in the accepted view");
    }

    [Fact]
    public async Task ReadDocument_HidesPendingSuggestions_AtViewLevel()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document);
        await _t.SectionSuggestionAsync(document, section, ("replace", blocks[1], "Starter is $15"), ("insert_after", blocks[2], "Canary is $99"));

        var result = await _t.CallAsync(_t.Viewer, "read_document", new { documentId = document });

        result.Structured.GetProperty("access").GetString().Should().Be("View");
        result.Structured.GetProperty("suggestions").GetArrayLength().Should().Be(0);
        result.Structured.GetProperty("blocks").EnumerateArray()
            .Should().OnlyContain(b => b.GetProperty("pendingSuggestionIds").GetArrayLength() == 0);
        result.Structured.GetRawText().Should().NotContain("Canary").And.NotContain("$15");
        result.Text.Should().NotContain("Canary").And.NotContain("$15");
    }

    [Fact]
    public async Task ReadDocument_PagesALongDocument_EachPageWithinTheBound()
    {
        var lines = Enumerable.Range(0, 5000).Select(i => $"Line {i:D4} " + new string((char)('a' + i % 26), 120)).ToList();
        var document = await _t.Live.CreateDocumentAsync(string.Join("\n", lines), _t.Owner);
        var ids = _t.Collab.BlockIds(document);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await _t.CallAsync(_t.Member, "read_document", new { documentId = document, fromBlock = cursor, maxBlocks = 500 });
            pages++;
            var blocks = page.Structured.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToList();
            blocks.Should().NotBeEmpty();
            seen.AddRange(blocks);
            cursor = page.NextCursor;
            page.Truncated.Should().Be(cursor is not null);
        } while (cursor is not null && pages < 100);

        seen.Should().Equal(ids, "every block is read once, in document order");
        pages.Should().BeGreaterThan(5000 / 500, "pages hold at most 500 blocks, and the bound cuts them shorter");
    }

    [Fact]
    public async Task ReadDocument_CutsAHugeBlock_AndRefusesAnUnknownStart()
    {
        var huge = "Big " + new string('z', 100 * 1024);
        var document = await _t.Live.CreateDocumentAsync($"# Title\n{huge}\nAfter", _t.Owner);

        var result = await _t.CallAsync(_t.Member, "read_document", new { documentId = document });

        var block = result.Structured.GetProperty("blocks")[1];
        block.GetProperty("truncated").GetBoolean().Should().BeTrue();
        block.GetProperty("markdown").GetString()!.Length.Should().Be(ReadDocumentTool.MaxBlockMarkdownBytes);
        block.GetProperty("hash").GetString().Should().Be(Fakes.LiveCollabClient.Hash(huge), "the hash is still the whole block's");

        await _t.RefusedAsync(_t.Member, "read_document", new { documentId = document, fromBlock = "nope" }, ToolErrors.InvalidInput);
    }

    [Fact]
    public async Task ListSuggestions_ViewersSeeResolvedOnes()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document);
        var suggestion = await _t.SectionSuggestionAsync(document, section, ("replace", blocks[1], "Starter is $15"));

        var member = await _t.CallAsync(_t.Member, "list_suggestions", new { documentId = document, status = "Pending" });
        var listed = member.Structured.GetProperty("suggestions").EnumerateArray().Should().ContainSingle().Subject;
        listed.GetProperty("id").GetGuid().Should().Be(suggestion);
        listed.GetProperty("edits")[0].GetProperty("op").GetString().Should().Be("replace");

        var viewer = await _t.CallAsync(_t.Viewer, "list_suggestions", new { documentId = document });
        viewer.Structured.GetProperty("suggestions").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ListSuggestions_SaysWhatAWaitingOneWrites()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document);
        var suggestion = await _t.SectionSuggestionAsync(document, section,
            ("replace", blocks[1], "Starter is **$15**"), ("insert_after", blocks[2], "Team is $50"), ("delete", blocks[2], ""));

        (await EditsAsync(suggestion)).Should().Equal(("replace", "Starter is **$15**"), ("insert_after", "Team is $50"), ("delete", null));

        await _t.CallAsync(_t.Member, "reject_suggestion", new { suggestionId = suggestion });
        (await EditsAsync(suggestion)).Select(e => e.Markdown).Should().OnlyContain(text => text == null, "nothing of it waits any more");

        async Task<List<(string? Op, string? Markdown)>> EditsAsync(Guid id) =>
            (await _t.CallAsync(_t.Member, "list_suggestions", new { documentId = document })).Structured.GetProperty("suggestions").EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == id).GetProperty("edits").EnumerateArray()
            .Select(e => (e.GetProperty("op").GetString(), e.GetProperty("markdown").GetString())).ToList();
    }

    /// <summary>People type theirs into the document, which has the only copy.</summary>
    [Fact]
    public async Task ListSuggestions_SaysWhatAPersonSuggests()
    {
        var document = await _t.DocumentAsync();
        var starter = _t.Collab.BlockIds(document)[1];
        var suggestion = Suggestion.ForPerson(Guid.NewGuid(), _t.Live.Acme.Id, document, _t.Member.Id, "Max", DateTime.UtcNow);
        _t.Live.Store.Suggestions.Add(suggestion);
        _t.Collab.SuggestAsPerson(document, suggestion.Id, "replace", starter, "Starter is $15");
        var added = _t.Collab.SuggestAsPerson(document, suggestion.Id, "insert_after", starter, "Team is $20");
        _t.Live.Store.SuggestionChanges.AddRange([
            new SuggestionChange(suggestion.Id, starter, "paragraph", "change", [new("equal", "Starter is "), new("delete", "$12"), new("insert", "$15")]),
            new SuggestionChange(suggestion.Id, added, "paragraph", "insert", [new("insert", "Team is $20")])
        ]);

        var listed = (await _t.CallAsync(_t.Owner, "list_suggestions", new { documentId = document })).Structured.GetProperty("suggestions")[0];

        listed.GetProperty("edits").EnumerateArray().Select(e => (e.GetProperty("op").GetString(), e.GetProperty("markdown").GetString()))
            .Should().BeEquivalentTo([("replace", "Starter is $15"), ("insert", "Team is $20")]);
    }

    [Fact]
    public async Task ListSuggestions_LeavesOutTheLongestTexts_RatherThanASuggestion()
    {
        var document = await _t.DocumentAsync();
        var blocks = _t.Collab.BlockIds(document);
        var section = await _t.SectionAsync(document);
        await _t.SectionSuggestionAsync(document, section,
            [("replace", blocks[1], "Starter is $15"), .. Enumerable.Range(0, 5).Select(_ => ("insert_after", blocks[2], new string('x', 60_000)))]);

        var answer = (await _t.CallAsync(_t.Member, "list_suggestions", new { documentId = document })).Structured;

        answer.GetProperty("truncated").GetBoolean().Should().BeFalse();
        answer.GetProperty("suggestions")[0].GetProperty("edits").EnumerateArray().Select(e => e.GetProperty("markdown").GetString())
            .Should().Equal("Starter is $15", null, null, null, null, null);
    }

    [Fact]
    public async Task ByteLimitedComments_VisitEveryThreadAndEveryReply()
    {
        var doc = await _t.DocumentAsync();
        var expected = new List<Guid>();
        for (var i = 0; i < 21; i++)
        {
            var time = DateTime.UtcNow.AddDays(-i);
            var thread = Arxtic.Domain.Collaboration.CommentThread.Start(Guid.NewGuid(), _t.Live.Acme.Id, doc, _t.Member.Id, false, null, null, time);
            for (var j = 0; j < (i == 3 ? 25 : 1); j++)
                expected.Add(thread.AddComment(_t.Member.Id, new string('x', 8000), time.AddSeconds(j)).Id);
            _t.Collaboration.Comments.Threads.Add(thread);
        }
        var received = new List<Guid>();
        string? cursor = null;
        do
        {
            var result = await _t.CallAsync(_t.Member, "list_comments",
                cursor is null ? new { documentId = doc } : (object)new { documentId = doc, cursor });
            var threads = result.Structured.GetProperty("threads");
            threads.GetArrayLength().Should().BePositive();
            foreach (var thread in threads.EnumerateArray())
                received.AddRange(thread.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()));
            cursor = result.Structured.GetProperty("nextCursor").GetString();
            received.Count.Should().BeLessThanOrEqualTo(expected.Count);
        } while (cursor != null);
        received.Should().Equal(expected);
    }

    [Fact]
    public async Task ListComments_ListsThreads_ForCommentLevelAndAbove()
    {
        var document = await _t.DocumentAsync();
        await _t.Collaboration.StartThreadAsync(_t.Member, document, _t.Collaboration.AnchoredOn(document, "Is this current?"));

        var result = await _t.CallAsync(_t.Owner, "list_comments", new { documentId = document, status = "Open" });

        var thread = result.Structured.GetProperty("threads").EnumerateArray().Should().ContainSingle().Subject;
        thread.GetProperty("comments")[0].GetProperty("body").GetString().Should().Be("Is this current?");
        thread.GetProperty("anchor").GetProperty("quote").GetString().Should().Be("Starter");
        await _t.RefusedAsync(_t.Viewer, "list_comments", new { documentId = document }, ToolErrors.Forbidden);
    }

    [Fact]
    public async Task SectionStatus_ShowsTheSectionAndItsLastRuns()
    {
        var document = await _t.DocumentAsync();
        var section = await _t.SectionAsync(document);

        var result = await _t.CallAsync(_t.Viewer, "section_status", new { sectionId = section });

        result.Structured.GetProperty("section").GetProperty("id").GetGuid().Should().Be(section);
        result.Structured.GetProperty("section").GetProperty("title").GetString().Should().Be("Pricing");
        result.Structured.GetProperty("runs").GetArrayLength().Should().BeLessThanOrEqualTo(SectionStatusTool.Runs);
    }

    [Fact]
    public async Task ListSources_ByProjectOrDocument_WithoutConnectionSettings()
    {
        var document = await _t.DocumentAsync();
        var source = _t.Live.AddSource();
        _t.Live.Sources.Sources.Add(new Source(_t.Live.Elsewhere.Id, ConnectorType.WebPage, "Theirs", """{"url":"https://example.com/x"}"""));

        var byProject = await _t.CallAsync(_t.Viewer, "list_sources", new { projectId = _t.Live.Roadmap.Id });
        var listed = byProject.Structured.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        listed.GetProperty("id").GetGuid().Should().Be(source.Id);
        listed.GetProperty("url").GetString().Should().Be("https://example.com/pricing");
        listed.TryGetProperty("connectionConfig", out _).Should().BeFalse();

        var byDocument = await _t.CallAsync(_t.Viewer, "list_sources", new { documentId = document });
        byDocument.Structured.GetProperty("sources").GetArrayLength().Should().Be(1);

        await _t.RefusedAsync(_t.Member, "list_sources", new { projectId = _t.Live.Elsewhere.Id }, ToolErrors.NotFound);
        (await _t.RefusedAsync(_t.Member, "list_sources", new { projectId = _t.Live.Roadmap.Id, documentId = document }, ToolErrors.InvalidInput))
            .Message.Should().Be("input: give projectId or documentId, not both");
        (await _t.RefusedAsync(_t.Member, "list_sources", new { }, ToolErrors.InvalidInput))
            .Message.Should().Be("input: give projectId or documentId");
    }

    [Fact]
    public async Task ReadSource_IsTheAssistants_AndReadsTheLatestSnapshotInParts()
    {
        var document = await _t.DocumentAsync();
        var source = _t.Live.AddSource();
        var text = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"Plan {i} costs ${i}"));
        _t.Live.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, text, "hash", null, null, null, null));
        var assistant = _t.Caller(_t.Member, ToolScope.Read, client: ToolClient.Assistant);

        var parts = new List<string>();
        string? cursor = null;
        do
        {
            var part = await _t.CallAsync(assistant, "read_source", new { documentId = document, sourceId = source.Id, cursor, maxChars = 5000 });
            var chunk = part.Structured.GetProperty("text").GetString()!;
            chunk.Length.Should().BeLessThanOrEqualTo(5000);
            parts.Add(chunk);
            cursor = part.NextCursor;
        } while (cursor is not null);
        string.Concat(parts).Should().Be(text);
        parts.Take(parts.Count - 1).Should().OnlyContain(p => p.EndsWith('\n'), "parts end at a line break");

        var elsewhere = new Source(_t.Live.Elsewhere.Id, ConnectorType.WebPage, "Theirs", null);
        _t.Live.Sources.Sources.Add(elsewhere);
        await _t.RefusedAsync(assistant, "read_source", new { documentId = document, sourceId = elsewhere.Id }, ToolErrors.NotFound);
        _t.Tools(ToolClient.Mcp).Should().NotContain(t => t.Name == "read_source");
    }

    private static IEnumerable<string?> Names(JsonElement list) => list.EnumerateArray().Select(p => p.GetProperty("name").GetString());

}
