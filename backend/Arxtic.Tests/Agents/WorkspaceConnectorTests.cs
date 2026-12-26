using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Api.Mcp;
using Arxtic.Application.Agents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Arxtic.Tests.Agents;

/// <summary>Assistants that someone connected in Accounts, through the real MCP endpoint. Only Accounts is a stand-in.</summary>
public sealed class WorkspaceConnectorTests : IAsyncLifetime
{
    private static readonly string Token = "jgmcp_" + new string('a', 43);
    private const string Preview = "ui://arxtic/document.html";
    private static readonly string App = FakeAccounts.Settings["App:PublicUrl"]!;

    private readonly InMemoryDocumentVersionRepository _versions = new();
    private readonly McpHarness _h;
    private string _role = "member";
    private string _scope = string.Join(' ', AgentScopes.OAuthNames);
    private string _state = "";

    public WorkspaceConnectorTests()
    {
        _h = new McpHarness(more: services => services.AddSingleton<IDocumentVersionRepository>(_versions));
        _h.Factory.Accounts.Connection = Describe;
        _h.Acme.Update(_h.Acme.Name, _h.Acme.Slug, TestWorkspaces.Everything, revision: 17);
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Discovery_widget_and_allowed_tools_match_this_grant()
    {
        var http = _h.Factory.CreateClient();
        var challenge = await _h.PostAsync(null, McpHarness.Initialize());
        challenge.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        challenge.Headers.WwwAuthenticate.ToString().Should().Contain(App + "/.well-known/oauth-protected-resource/mcp");
        foreach (var suffix in new[] { "", "/mcp" })
        {
            var metadata = await http.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource" + suffix);
            metadata.GetProperty("authorization_servers")[0].GetString().Should().Be(FakeAccounts.Url);
            metadata.GetProperty("resource").GetString().Should().Be(App + "/mcp");
            metadata.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()).Should().Equal(AgentScopes.OAuthNames);
        }

        await using var client = await _h.ConnectAsync(Token);
        var tools = await client.ListToolsAsync();
        tools.Should().HaveCount(24);
        tools.Select(t => t.Name).Should().NotContain(["read_source", FakeWriteTool.ToolName]);
        tools.Should().OnlyContain(t => t.ProtocolTool.Title != null && t.ProtocolTool.Meta!["securitySchemes"] != null);
        tools.Single(t => t.Name == "read_document").ProtocolTool.Meta!["ui"]!["resourceUri"]!.ToString().Should().Be(Preview);
        (await client.CallToolAsync(FakeWriteTool.ToolName)).IsError.Should().BeTrue();
        _h.Writes.Calls.Should().BeEmpty();
        var resource = await client.ReadResourceAsync(Preview);
        var widget = resource.Contents.Single().Should().BeOfType<TextResourceContents>().Subject;
        widget.Text.Should().Contain(App).And.Contain("ui/notifications/tool-result").And.NotContain("innerHTML");
        widget.MimeType.Should().Be("text/html;profile=mcp-app");
        (await _h.GetAsync(Token, _h.Url("documents"))).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a connection opens /mcp only");
    }

    [Fact]
    public async Task Direct_edits_use_real_hashes_report_conflicts_and_leave_flagged_edits_for_human_review()
    {
        _scope = "arxtic.read arxtic.apply";
        await using var client = await _h.ConnectAsync(Token);
        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Should().Contain("create_document").And.NotContain("propose_edits");
        var project = await client.CallToolAsync("create_project", new Dictionary<string, object?> { ["name"] = "Research" });
        var id = Success(project).GetProperty("projectId").GetGuid();
        var created = await client.CallToolAsync("create_document", new Dictionary<string, object?>
        {
            ["projectId"] = id, ["title"] = "Roadmap", ["markdown"] = "# Product\nOpening paragraph\nSecond paragraph\nOne more paragraph"
        });
        var doc = Success(created).GetProperty("documentId").GetGuid();
        var args = new Dictionary<string, object?> { ["documentId"] = doc };
        var read = await client.CallToolAsync("read_document", args);
        var block = Success(read).GetProperty("blocks")[1];
        read.Meta!["documentUrl"]!.ToString().Should().Be($"{App}/w/{_h.Acme.Slug}/d/{doc:D}");
        Dictionary<string, object?> Edit(JsonElement baseBlock, string text) => new()
        {
            ["documentId"] = doc, ["summary"] = "Clarify the opening",
            ["edits"] = new[] { new { op = "replace", block = baseBlock.GetProperty("id").GetString(),
                markdown = text, baseHash = baseBlock.GetProperty("hash").GetString() } }
        };
        var applied = Success(await client.CallToolAsync("apply_edits", Edit(block, "Opening paragraph with more detail")));
        applied.GetProperty("suggestedInstead").GetBoolean().Should().BeFalse();
        _h.Tools.Live.Store.Suggestions.Single().AuthorName.Should().StartWith("Claude (");
        var conflict = await client.CallToolAsync("apply_edits", Edit(block, "Stale change"));
        (conflict.IsError == true || Success(conflict).GetProperty("conflicts").GetArrayLength() > 0).Should().BeTrue();
        var fresh = Success(await client.CallToolAsync("read_document", args)).GetProperty("blocks")[1];
        fresh.GetProperty("markdown").GetString().Should().Be("Opening paragraph with more detail");
        var flagged = Success(await client.CallToolAsync("apply_edits", Edit(fresh, "Opening paragraph with $999 extra")));
        flagged.GetProperty("suggestedInstead").GetBoolean().Should().BeTrue();
        var history = _versions.Add(doc, DocumentVersionReason.Auto);
        Success(await client.CallToolAsync("list_versions", args)).GetProperty("versions")[0].GetProperty("versionId").GetGuid().Should().Be(history.Id);
        for (var i = 2; i <= 250; i++) _versions.Add(doc, DocumentVersionReason.Auto);
        _versions.Versions.RemoveAll(v => v.Version.Number == 150);
        var numbers = new List<int>();
        while (true)
        {
            var page = Success(await client.CallToolAsync("list_versions", args));
            numbers.AddRange(page.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("number").GetInt32()));
            if (!page.GetProperty("truncated").GetBoolean()) break;
            args["beforeNumber"] = numbers[^1];
            numbers.Count.Should().BeLessThan(250);
        }
        numbers.Should().Equal(Enumerable.Range(1, 250).Where(n => n != 150).Reverse());
        args.Remove("beforeNumber");
        args["versionId"] = history.Id;
        Success(await client.CallToolAsync("read_version", args)).GetProperty("markdown").GetString().Should().Be("Version 1");
    }

    [Fact]
    public async Task Access_is_rechecked_for_every_request_and_bound_to_one_current_membership()
    {
        _scope = "arxtic.read arxtic.suggest";
        await using var client = await _h.ConnectAsync(Token);
        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Should().Contain("create_document").And.NotContain("apply_edits");
        var args = new Dictionary<string, object?> { ["title"] = "Draft", ["projectId"] = _h.Tools.Live.Elsewhere.Id };
        _h.Factory.Workspaces.AddMember(_h.Other, _h.Member, WorkspaceRole.Member);
        (await client.CallToolAsync("create_document", args)).IsError.Should().BeTrue("the selected workspace alone is authorized");
        args["projectId"] = _h.Tools.Live.Roadmap.Id;
        args["markdown"] = "A proposed introduction";
        var draft = Success(await client.CallToolAsync("create_document", args));
        draft.GetProperty("suggestionId").GetGuid().Should().NotBeEmpty();
        _scope = "arxtic.read";
        (await client.CallToolAsync("create_document", args)).IsError.Should().BeTrue();
        (await client.CallToolAsync("list_projects", new Dictionary<string, object?> { ["workspace"] = _h.Other.Slug })).IsError.Should().BeTrue();
        _scope = "arxtic.read arxtic.apply";
        _role = "viewer";
        await NeedsSignIn();
        _h.SetRole(_h.Member, WorkspaceRole.Viewer);
        (await client.ListToolsAsync()).Should().OnlyContain(t => t.ProtocolTool.Annotations!.ReadOnlyHint == true);
        (await client.CallToolAsync("create_project", new Dictionary<string, object?> { ["name"] = "No" })).IsError.Should().BeTrue();
        _h.RemoveMember(_h.Member);
        await NeedsSignIn();
    }

    [Theory]
    [InlineData("wrong workspace")]
    [InlineData("stale")]
    [InlineData("plan change")]
    [InlineData("renamed and plan change")]
    public async Task A_good_grant_whose_workspace_moved_on_asks_for_a_sign_in_and_keeps_the_connection(string state)
    {
        _state = state;
        await NeedsSignIn();
        _state = "";
        (await _h.PostAsync(Token, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_newer_revision_with_the_same_role_and_plan_keeps_working()
    {
        _state = "renamed";
        await using var client = await _h.ConnectAsync(Token);
        Success(await client.CallToolAsync("list_projects")).GetProperty("projects").GetArrayLength().Should().BePositive();
    }

    [Theory]
    [InlineData("expired", HttpStatusCode.Unauthorized)]
    [InlineData("other product", HttpStatusCode.ServiceUnavailable)]
    [InlineData("missing scope", HttpStatusCode.Unauthorized)]
    [InlineData("foreign scope", HttpStatusCode.Unauthorized)]
    [InlineData("revoked", HttpStatusCode.Unauthorized)]
    public async Task Fails_closed_on_invalid_or_revoked_grants(string state, HttpStatusCode refusal)
    {
        (await _h.PostAsync(Token, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
        _state = state;
        (await _h.PostAsync(Token, McpHarness.Initialize())).StatusCode.Should().Be(refusal);
    }

    [Fact]
    public async Task A_plan_without_agents_refuses_the_connection()
    {
        TestWorkspaces.SetPlan(_h.Acme, TestWorkspaces.Without(EntitlementKeys.Features.Agents));
        _state = "without agents";
        var response = await _h.PostAsync(Token, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
        Assert.Equal("API keys and agents aren't included in this workspace's plan.",
            (await McpHarness.ReadMessageAsync(response)).GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_outage_of_accounts_does_not_end_the_connection()
    {
        _h.Factory.Accounts.Away = true;
        var response = await _h.PostAsync(Token, McpHarness.Initialize());
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.WwwAuthenticate.Should().BeEmpty();
        _h.Factory.Accounts.Away = false;
        (await _h.PostAsync(Token, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task No_credentials_source_urls_or_template_overrides()
    {
        _h.Tools.Live.AddSource("https://example.test/feed?signature=hidden");
        await using var client = await _h.ConnectAsync(Token);
        var args = new Dictionary<string, object?> { ["projectId"] = _h.Tools.Live.Roadmap.Id };
        var sources = Success(await client.CallToolAsync("list_sources", args));
        sources.GetRawText().Should().NotContain("signature=hidden");
        sources.GetProperty("sources")[0].GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null);
        var templates = Success(await client.CallToolAsync("list_templates"));
        templates.GetRawText().Should().Contain("research-digest").And.NotContain("GoogleDrive");
        args["title"] = "A template";
        args["templateKey"] = "research-digest";
        args["inputs"] = new { feed = new { connector = "Api", config = new { url = "https://example.test" } } };
        (await client.CallToolAsync("create_document", args)).IsError.Should().BeTrue();
        var address = new Dictionary<string, object?>
        {
            ["projectId"] = _h.Tools.Live.Roadmap.Id, ["name"] = "Page", ["connector"] = "WebPage",
            ["config"] = new { url = "https://user:password@example.test/" }
        };
        (await client.CallToolAsync("add_source", address)).IsError.Should().BeTrue();
    }

    private async Task NeedsSignIn()
    {
        var response = await _h.PostAsync(Token, McpHarness.Initialize());
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.WwwAuthenticate.Should().BeEmpty("a 401 challenge would make the client drop a good connection");
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("connection-needs-sign-in");
    }

    private static JsonElement Success(CallToolResult response)
    {
        response.IsError.Should().NotBe(true, response.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return response.StructuredContent!.Value;
    }

    /// <summary>What Accounts says about the token now.</summary>
    private object? Describe(JsonElement asked)
    {
        Assert.Equal((Token, "arxtic", App + "/mcp"),
            (asked.GetProperty("token").GetString(), asked.GetProperty("product").GetString(), asked.GetProperty("resource").GetString()));
        if (_state == "revoked")
            return null;
        var plan = _state switch
        {
            "plan change" or "renamed and plan change" => TestWorkspaces.Limited("projects", 1),
            "without agents" => TestWorkspaces.Without("agents"),
            _ => TestWorkspaces.Everything
        };
        var revision = _state switch { "stale" => 16, "renamed" or "renamed and plan change" or "without agents" => 18, _ => 17 };
        return new
        {
            active = true, sub = _h.Member.Sub, aud = _state == "other product" ? App + "/another" : App + "/mcp",
            client_id = "client", client_name = "Claude", connection_id = "connection",
            scope = _state switch { "missing scope" => "arxtic.apply", "foreign scope" => "arxtic.read chaox.read", _ => _scope },
            exp = _state == "expired" ? 0L : DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            workspace = JsonDocument.Parse(TestWorkspaces.Entry(
                "team", _state == "wrong workspace" ? "ws_other" : _h.Acme.ExternalId, "acme", "Acme", _role, plan, revision)).RootElement
        };
    }
}
