using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Answers;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Tools;
using Arxtic.Domain.Users;
using Arxtic.Tests.Assistant;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Answers;

/// <summary>
/// Ask your workspace over the API in memory (CONTRACTS C49.4): who may ask, the gates, the shared limits, metering, the
/// run as the assistant's, follow-ups, the person's recent questions, and <c>find_passages</c> (C49.5).
/// </summary>
public sealed class AskApiTests : IAsyncLifetime
{
    private AssistantApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new AssistantApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<HttpResponseMessage> AskAsync(User user, object body, AssistantApiHarness? h = null) =>
        (h ?? _h).As(user).PostAsJsonAsync((h ?? _h).Live.Url("ask"), body);

    private async Task<Guid> StartAsync(User user, object body)
    {
        var response = await AskAsync(user, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, text);
        var runId = JsonDocument.Parse(text).RootElement.GetProperty("runId").GetGuid();
        response.Headers.Location!.ToString().Should().EndWith($"/assistant/runs/{runId}");
        return runId;
    }

    /// <summary>A document of Acme's Roadmap project that search finds.</summary>
    private async Task<Guid> FoundDocumentAsync(string markdown = "# Pricing\nStarter is $12 per seat\nPro is $30 per seat")
    {
        var document = await _h.DocumentAsync(markdown);
        _h.Tools.Search.Results.Add(new SearchMatch(document, _h.Live.Roadmap.Id, "Pricing", "", DateTime.UtcNow));
        return document;
    }

    [Fact]
    public async Task AMember_AsksTheWorkspace_AndGetsAnAnswerCitingTheDocumentsBlock_Metered()
    {
        var document = await FoundDocumentAsync();
        var blocks = _h.Collab.BlockIds(document);
        _h.Ai.Then(request => new
        {
            answer = "Starter is $12 per seat (Pricing).",
            citations = new object[] { new { key = "b2", quote = "Starter is $12 per seat" } }
        });

        var runId = await StartAsync(_h.Member, new { question = "What does the Starter plan cost per seat?" });
        var run = await _h.WaitAsync(_h.Member, runId);

        run.GetProperty("status").GetString().Should().Be("Succeeded", run.ToString());
        run.GetProperty("mode").GetString().Should().Be("workspace");
        run.GetProperty("documentId").ValueKind.Should().Be(JsonValueKind.Null);
        run.GetProperty("projectId").ValueKind.Should().Be(JsonValueKind.Null);
        run.GetProperty("answer").GetString().Should().Be("Starter is $12 per seat (Pricing).");
        var citation = run.GetProperty("citations").EnumerateArray().Single();
        citation.GetProperty("verified").GetBoolean().Should().BeTrue();
        citation.GetProperty("documentId").GetGuid().Should().Be(document);
        citation.GetProperty("blockId").GetString().Should().Be(blocks[1]);
        citation.GetProperty("label").GetString().Should().Be(_h.Live.Documents.Documents.Single(d => d.Id == document).Title, "the document's own title");
        run.GetProperty("stepLog").EnumerateArray().Select(s => s.GetProperty("tool").GetString()).Should().Equal("search", "read_document");

        var request = _h.Ai.Requests.Single();
        request.Name.Should().Be("workspace_answer");
        request.Prompt.Should().Contain("<block key=\"b2\" type=\"paragraph\"><![CDATA[Starter is $12 per seat]]></block>");
        request.Prompt.Should().Contain("project=\"Roadmap\"");
        _h.Usage.Reserved.Select(r => r.Operation).Should().Equal($"assistant-run:{runId}:1");
        _h.Usage.Reserved.Single().AccountSub.Should().Be(_h.Member.Sub);
        _h.Usage.Committed.Should().Equal(($"assistant-run:{runId}:1", 1200m));
        _h.Tools.Search.LastRequest!.Value.Scope.WorkspaceId.Should().Be(_h.Tools.Acme.Id);
    }

    [Fact]
    public async Task Viewers_Are403_AndGuestsAndOutsiders404()
    {
        (await AskAsync(_h.Viewer, new { question = "Hi there" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AskAsync(_h.Tools.GuestViewer, new { question = "Hi there" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AskAsync(_h.Outsider, new { question = "Hi there" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Runs.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task AiOff_TheAssistantOff_OrAnswersOff_AreRefused_AndConfigSaysSo()
    {
        await using var noAi = new AssistantApiHarness(ai: false);
        (await AskAsync(noAi.Member, new { question = "Hi there" }, noAi)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using var noAssistant = new AssistantApiHarness(new() { ["Assistant:Enabled"] = "false" });
        (await AskAsync(noAssistant.Member, new { question = "Hi there" }, noAssistant)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using var off = new AssistantApiHarness(new() { ["Answers:Enabled"] = "false" });
        var refused = await AskAsync(off.Member, new { question = "Hi there" }, off);
        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("type").GetString(), problem.GetProperty("feature").GetString()).Should().Be(("feature-disabled", "answers"));

        async Task<bool> Feature(AssistantApiHarness h) =>
            (await (await h.As(h.Member).GetAsync("/api/config")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("settings").GetProperty("answers").GetBoolean();
        (await Feature(_h), await Feature(off), await Feature(noAssistant), await Feature(noAi)).Should().Be((true, false, false, false));
    }

    [Fact]
    public async Task NothingFound_IsAnAnswerWithoutAModelCall()
    {
        var run = await _h.WaitAsync(_h.Member, await StartAsync(_h.Member, new { question = "What about the Lisbon lease?" }));

        run.GetProperty("status").GetString().Should().Be("Succeeded");
        run.GetProperty("answer").GetString().Should().Be(WorkspaceAnswerer.NothingFound);
        _h.Ai.Requests.Should().BeEmpty();
        _h.Usage.Reserved.Should().BeEmpty();
    }

    [Fact]
    public async Task AQuestionLimitedToAProject_SearchesOnlyIt_AndAnotherWorkspacesProjectIs404()
    {
        var run = await _h.WaitAsync(_h.Member, await StartAsync(_h.Member, new { question = "pricing", projectId = _h.Live.Roadmap.Id }));

        run.GetProperty("projectId").GetGuid().Should().Be(_h.Live.Roadmap.Id);
        run.GetProperty("answer").GetString().Should().Be(WorkspaceAnswerer.NothingFoundInProject);
        _h.Tools.Search.LastRequest!.Value.Scope.ProjectId.Should().Be(_h.Live.Roadmap.Id);
        (await AskAsync(_h.Member, new { question = "pricing", projectId = _h.Live.Elsewhere.Id })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AFollowUp_CarriesTheEarlierTurn_OnlyFromTheSamePersonsQuestions()
    {
        await FoundDocumentAsync();
        _h.Ai.Then(new { answer = "Starter is $12 per seat.", citations = Array.Empty<object>() })
            .Then(new { answer = "Pro is $30 per seat.", citations = Array.Empty<object>() });
        var first = await StartAsync(_h.Member, new { question = "What does Starter cost?" });
        await _h.WaitAsync(_h.Member, first);

        var second = await _h.WaitAsync(_h.Member, await StartAsync(_h.Member, new { question = "and Pro?", previousRunId = first }));

        second.GetProperty("previousRunId").GetGuid().Should().Be(first);
        _h.Ai.Requests[1].Prompt.Should().Contain("<turn><question><![CDATA[What does Starter cost?]]></question><answer><![CDATA[Starter is $12 per seat.]]></answer></turn>");
        (await AskAsync(_h.Owner, new { question = "and Pro?", previousRunId = first })).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "someone else's question");
        var document = await _h.DocumentAsync();
        _h.Ai.Then(AssistantApiHarness.Tool("read_document")).Then(new { kind = "answer", answer = "Hi.", citations = Array.Empty<object>() });
        var onDocument = await _h.StartAsync(_h.Member, document, new { prompt = "Hi there" });
        await _h.WaitAsync(_h.Member, onDocument);
        (await AskAsync(_h.Member, new { question = "and Pro?", previousRunId = onDocument })).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a conversation about a document stays on it");
    }

    [Fact]
    public async Task Recent_ListsThePersonsOwnQuestions_NewestFirst()
    {
        await _h.WaitAsync(_h.Member, await StartAsync(_h.Member, new { question = "First question here" }));
        await _h.WaitAsync(_h.Member, await StartAsync(_h.Member, new { question = "Second question here" }));
        await _h.WaitAsync(_h.Owner, await StartAsync(_h.Owner, new { question = "The owner's question" }));

        var recent = await (await _h.As(_h.Member).GetAsync(_h.Live.Url("ask/recent"))).Content.ReadFromJsonAsync<JsonElement>();

        recent.EnumerateArray().Select(q => q.GetProperty("question").GetString()).Should().Equal("Second question here", "First question here");
        recent[0].GetProperty("status").GetString().Should().Be("Succeeded");
        (await _h.As(_h.Outsider).GetAsync(_h.Live.Url("ask/recent"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AskShares_TheAssistantsLimits_AndRefusesBadInput()
    {
        await using var h = new AssistantApiHarness(new() { ["Assistant:RequestsPerHour"] = "1" });
        (await AskAsync(h.Member, new { question = "First question here" }, h)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var refused = await AskAsync(h.Member, new { question = "Second question here" }, h);
        refused.StatusCode.Should().Be((HttpStatusCode)429);
        refused.Headers.RetryAfter.Should().NotBeNull();

        (await AskAsync(_h.Member, new { question = "  " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AskAsync(_h.Member, new { question = new string('x', 4001) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var document = await _h.DocumentAsync();
        (await _h.AskAsync(_h.Member, document, new { mode = "workspace", prompt = "Hi there" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task FindPassages_GivesMcpClientsTheMatchingBlocks_ForAnyMember()
    {
        var document = await FoundDocumentAsync();
        var blocks = _h.Collab.BlockIds(document);

        var result = await _h.Tools.CallAsync(_h.Viewer, "find_passages", new { question = "Starter price per seat" });

        var found = result.Structured.GetProperty("documents").EnumerateArray().Single();
        found.GetProperty("documentId").GetGuid().Should().Be(document);
        found.GetProperty("project").GetString().Should().Be("Roadmap");
        found.GetProperty("passages").EnumerateArray().Select(p => p.GetProperty("blockId").GetString()).Should().Contain(blocks[1]);
        _h.Tools.Tools(ToolClient.Mcp).Select(t => t.Name).Should().Contain("find_passages");
        _h.Tools.Tools(ToolClient.Assistant).Select(t => t.Name).Should().NotContain("find_passages");
        await _h.Tools.RefusedAsync(_h.Tools.Caller(_h.Member, workspace: _h.Tools.Other), "find_passages", new { question = "Starter" }, ToolErrors.NotFound);
        await _h.Tools.RefusedAsync(_h.Member, "find_passages", new { question = "Starter", projectId = _h.Live.Elsewhere.Id }, ToolErrors.NotFound);
        _h.Ai.Requests.Should().BeEmpty("finding passages calls no model");
    }
}
