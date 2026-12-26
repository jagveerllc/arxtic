using System.Text.Json;
using Arxtic.Application.Tools;
using Arxtic.Domain.LiveSections;
using FluentAssertions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Arxtic.Tests.Agents;

/// <summary>
/// The write tools over MCP (CONTRACTS C26.2, C27): listed as tools that change something, each refused without its
/// scope (<c>create_document</c> takes Suggest or Apply), and a real edit and a new document attributed to the agent.
/// </summary>
public sealed class McpWriteToolsTests : IAsyncLifetime
{
    /// <summary>The scopes each write tool accepts, as C26.2 says (not read from the tools).</summary>
    private static readonly Dictionary<string, string[]> Accepts = new()
    {
        ["propose_edits"] = ["suggest"],
        ["apply_edits"] = ["apply"],
        ["create_project"] = ["apply"],
        ["create_document"] = ["suggest", "apply"],
        ["accept_suggestion"] = ["apply"],
        ["reject_suggestion"] = ["apply"],
        ["comment"] = ["comment"],
        ["reply"] = ["comment"],
        ["add_source"] = ["manage"],
        ["create_live_section"] = ["manage"],
        ["update_live_section"] = ["manage"],
        ["run_section"] = ["manage"]
    };

    private readonly McpHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task The_write_tools_are_listed_as_changing_something()
    {
        await using var client = await _h.ConnectAsync(await _h.TokenAsync(_h.Member));
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name);
        foreach (var name in Accepts.Keys)
        {
            tools.Should().ContainKey(name);
            tools[name].ProtocolTool.Annotations!.ReadOnlyHint.Should().BeFalse(name);
        }
        tools.Values.Where(t => !Accepts.ContainsKey(t.Name))
            .Should().OnlyContain(t => t.ProtocolTool.Annotations!.ReadOnlyHint == true);
    }

    [Fact]
    public async Task Each_write_tool_needs_its_scope_and_create_document_takes_suggest_or_apply()
    {
        foreach (var scope in new[] { "read", "comment", "suggest", "apply", "manage" })
        {
            await using var client = await _h.ConnectAsync(await _h.TokenAsync(_h.Member, scope == "read" ? ["read"] : ["read", scope], name: $"Read + {scope}"));
            foreach (var (tool, accepts) in Accepts)
            {
                // The scope is checked before the input, so an empty input tells the two apart.
                var text = Text(await client.CallToolAsync(tool));
                if (accepts.Contains(scope))
                    text.Should().NotStartWith("insufficient-scope", $"{tool} with {scope}");
                else
                    text.Should().StartWith("insufficient-scope: ", $"{tool} with {scope}");
            }
        }
    }

    [Fact]
    public async Task A_proposed_edit_is_a_suggestion_by_the_agent_and_apply_is_refused_without_its_scope()
    {
        var documentId = await _h.Tools.DocumentAsync();
        await using var client = await _h.ConnectAsync(await _h.TokenAsync(_h.Member, ["read", "suggest"]));

        var read = await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = documentId });
        var block = read.StructuredContent!.Value.GetProperty("blocks").EnumerateArray()
            .Single(b => b.GetProperty("markdown").GetString() == "Starter is $12");
        var edits = new[]
        {
            new { op = "replace", block = block.GetProperty("id").GetString(), markdown = "Starter is $15", baseHash = block.GetProperty("hash").GetString() }
        };

        var proposed = await client.CallToolAsync("propose_edits",
            new Dictionary<string, object?> { ["documentId"] = documentId, ["summary"] = "Starter went up", ["edits"] = edits });
        proposed.IsError.Should().NotBe(true, Text(proposed));
        var suggestionId = proposed.StructuredContent!.Value.GetProperty("suggestionId").GetGuid();
        var stored = _h.Tools.Live.Store.Suggestions.Single(s => s.Id == suggestionId);
        stored.AuthorKind.Should().Be(SuggestionAuthorKind.Agent);
        stored.AuthorUserId.Should().Be(_h.Member.Id);
        stored.AuthorName.Should().Be("Claude (Max's agent)");
        stored.IsPending.Should().BeTrue();

        var applied = await client.CallToolAsync("apply_edits",
            new Dictionary<string, object?> { ["documentId"] = documentId, ["summary"] = "Directly", ["edits"] = edits });
        Text(applied).Should().StartWith("insufficient-scope: ");
        var accepted = await client.CallToolAsync("accept_suggestion", new Dictionary<string, object?> { ["suggestionId"] = suggestionId });
        Text(accepted).Should().StartWith("insufficient-scope: ");
        stored.IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_comment_is_the_persons_shown_via_the_tokens_name()
    {
        var documentId = await _h.Tools.DocumentAsync();
        await using var client = await _h.ConnectAsync(await _h.TokenAsync(_h.Member, ["read", "comment"], name: "Claude Code"));

        var started = await client.CallToolAsync("comment", new Dictionary<string, object?> { ["documentId"] = documentId, ["body"] = "Is this current?" });
        started.IsError.Should().NotBe(true, Text(started));
        var threadId = started.StructuredContent!.Value.GetProperty("id").GetGuid();
        var replied = await client.CallToolAsync("reply", new Dictionary<string, object?> { ["threadId"] = threadId, ["body"] = "Checked: it is." });
        replied.IsError.Should().NotBe(true, Text(replied));

        var thread = _h.Tools.Collaboration.Comments.Threads.Single(t => t.Id == threadId);
        thread.CreatedByUserId.Should().Be(_h.Member.Id);
        thread.Comments.Should().OnlyContain(c => c.AuthorUserId == _h.Member.Id && c.ViaAgent == "Claude Code");
    }

    [Fact]
    public async Task Create_document_waits_as_a_suggestion_with_suggest_and_is_content_with_apply()
    {
        var project = _h.Tools.Live.Roadmap.Id;
        await using var suggesting = await _h.ConnectAsync(await _h.TokenAsync(_h.Member, ["read", "suggest"], name: "Suggester"));
        var suggested = await suggesting.CallToolAsync("create_document",
            new Dictionary<string, object?> { ["projectId"] = project, ["title"] = "From an agent", ["markdown"] = "# Plan\nStep one" });
        suggested.IsError.Should().NotBe(true, Text(suggested));
        var suggestionId = suggested.StructuredContent!.Value.GetProperty("suggestionId");
        suggestionId.ValueKind.Should().Be(JsonValueKind.String);
        _h.Tools.Live.Store.Suggestions.Single(s => s.Id == suggestionId.GetGuid()).AuthorName.Should().Be("Suggester (Max's agent)");

        await using var applying = await _h.ConnectAsync(await _h.TokenAsync(_h.Member, ["read", "apply"], name: "Applier"));
        var direct = await applying.CallToolAsync("create_document",
            new Dictionary<string, object?> { ["projectId"] = project, ["title"] = "Direct", ["markdown"] = "# Plan\nStep one" });
        direct.IsError.Should().NotBe(true, Text(direct));
        direct.StructuredContent!.Value.TryGetProperty("suggestionId", out var none).Should().BeTrue();
        none.ValueKind.Should().Be(JsonValueKind.Null, "with apply the Markdown is the content");

        // A Viewer's agent can't create anything, whatever its token asked for.
        await using var viewer = await _h.ConnectAsync(await _h.TokenAsync(_h.Viewer, ["read"], name: "Viewer's"));
        Text(await viewer.CallToolAsync("create_document",
            new Dictionary<string, object?> { ["projectId"] = project, ["title"] = "No", ["markdown"] = "No" })).Should().StartWith("insufficient-scope: ");
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
