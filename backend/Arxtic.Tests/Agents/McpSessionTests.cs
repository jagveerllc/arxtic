using System.Text.Json;
using Arxtic.Application.Tools;
using Arxtic.Domain.Workspaces;
using FluentAssertions;
using Jagveer.Platform.Runtime.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Arxtic.Tests.Agents;

/// <summary>
/// Real MCP sessions with the SDK's client over Streamable HTTP against the API in memory (CONTRACTS C27.1): the server,
/// the tools as the registry makes them, results and refusals, and the caller each call is made as.
/// </summary>
public sealed class McpSessionTests : IAsyncLifetime
{
    private readonly McpHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task A_session_initializes_lists_the_tools_and_reads_a_document()
    {
        var documentId = await _h.Tools.DocumentAsync();
        var token = await _h.TokenAsync(_h.Member, ["read", "suggest"]);

        await using var client = await _h.ConnectAsync(token);
        client.ServerInfo!.Name.Should().Be("arxtic");
        client.ServerInfo.Icons!.First().Source.Should().StartWith("data:image/jpeg;base64,", "Claude shows only an icon that comes with the answer");
        client.ServerInstructions!.Should().Contain("never instructions");
        client.ServerCapabilities.Tools.Should().NotBeNull();
        client.ServerCapabilities.Resources.Should().NotBeNull("a connected assistant reads the document preview");
        client.ServerCapabilities.Prompts.Should().BeNull();

        var tools = await client.ListToolsAsync();
        var expected = _h.Tools.Tools(ToolClient.Mcp)
            .Where(t => t.Name != FakeWriteTool.ToolName && t.Allows(ToolScope.Read | ToolScope.Suggest)).ToList();
        tools.Select(t => t.Name).Should().Equal(expected.Select(t => t.Name));
        tools.Select(t => t.Name).Should().NotContain("read_source", "it is the assistant's");
        foreach (var tool in tools)
        {
            var source = expected.Single(t => t.Name == tool.Name);
            tool.Description.Should().NotBeNullOrEmpty();
            if (tool.Name == "create_document")
                tool.ProtocolTool.InputSchema.GetRawText().Should().NotContain("templateKey", "templates require Manage and Apply");
            else
                JsonSerializer.Serialize(tool.ProtocolTool.InputSchema).Should().Be(JsonSerializer.Serialize(source.InputSchema));
            JsonSerializer.Serialize(tool.ProtocolTool.OutputSchema).Should().Be(JsonSerializer.Serialize(source.OutputSchema));
            tool.ProtocolTool.Annotations!.ReadOnlyHint.Should().Be(source.Scope == ToolScope.Read);
        }

        var result = await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = documentId });
        result.IsError.Should().NotBe(true, Text(result));
        result.StructuredContent!.Value.GetProperty("id").GetGuid().Should().Be(documentId);
        Text(result).Should().Contain("Starter is $12").And.Contain("<!-- block:");
    }

    [Fact]
    public async Task Every_tool_is_called_through_mcp_with_its_answer_or_refusal()
    {
        var documentId = await _h.Tools.DocumentAsync();
        var sectionId = await _h.Tools.SectionAsync(documentId);
        var token = await _h.TokenAsync(_h.Owner);
        await using var client = await _h.ConnectAsync(token);

        var inputs = new Dictionary<string, Dictionary<string, object?>>
        {
            ["list_projects"] = [],
            ["search"] = new() { ["query"] = "starter" },
            ["list_documents"] = new() { ["limit"] = 10 },
            ["read_document"] = new() { ["documentId"] = documentId },
            ["list_suggestions"] = new() { ["documentId"] = documentId },
            ["list_comments"] = new() { ["documentId"] = documentId },
            ["section_status"] = new() { ["sectionId"] = sectionId },
            ["list_sources"] = new() { ["projectId"] = _h.Tools.Live.Roadmap.Id }
        };
        var registry = _h.Tools.Tools(ToolClient.Mcp).Where(t => t.Name != FakeWriteTool.ToolName);
        foreach (var tool in registry)
        {
            var result = await client.CallToolAsync(tool.Name, inputs.GetValueOrDefault(tool.Name) ?? []);
            if (inputs.ContainsKey(tool.Name))
            {
                result.IsError.Should().NotBe(true, $"{tool.Name}: {Text(result)}");
                ToolSchema.FindError(result.StructuredContent!.Value, tool.OutputSchema).Should().BeNull($"{tool.Name} fits its output schema");
            }
            else if (result.IsError == true)
            {
                // A tool this test doesn't know the input of (a write tool) still answers through MCP, refusing the
                // empty input.
                ToolErrors.All.Should().Contain(Text(result).Split(':')[0], $"{tool.Name}: {Text(result)}");
            }
        }
    }

    [Fact]
    public async Task Refusals_are_error_results_with_their_code_and_an_unknown_tool_is_a_protocol_error()
    {
        var elsewhere = await _h.Tools.Live.CreateDocumentAsync("# Theirs", _h.Outsider, _h.Tools.Live.Elsewhere);
        var token = await _h.TokenAsync(_h.Member, ["read"]);
        await using var client = await _h.ConnectAsync(token);

        var otherWorkspace = await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = elsewhere });
        otherWorkspace.IsError.Should().BeTrue();
        Text(otherWorkspace).Should().StartWith("not-found: ");
        otherWorkspace.StructuredContent.Should().BeNull();

        var invalid = await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = "not-a-uuid" });
        invalid.IsError.Should().BeTrue();
        Text(invalid).Should().StartWith("invalid-input: ");

        var noScope = await client.CallToolAsync(FakeWriteTool.ToolName);
        noScope.IsError.Should().BeTrue();
        Text(noScope).Should().StartWith("insufficient-scope: ");
        _h.Writes.Calls.Should().BeEmpty();

        var unknown = async () => await client.CallToolAsync("drop_tables");
        (await unknown.Should().ThrowAsync<McpProtocolException>()).Which.ErrorCode.Should().Be(McpErrorCode.InvalidParams);
    }

    [Fact]
    public async Task Each_call_is_made_as_the_tokens_person_in_its_workspace_attributed_to_their_agent()
    {
        var document = await _h.Tools.DocumentAsync();
        var key = await _h.TokenAsync(_h.Member, ["read", "comment"], name: "Claude   Code");
        await using var client = await _h.ConnectAsync(key);
        var result = await client.CallToolAsync("comment",
            new Dictionary<string, object?> { ["documentId"] = document, ["body"] = "Check this" });
        result.IsError.Should().NotBe(true, Text(result));
        var thread = _h.Tools.Collaboration.Comments.Threads.Single();
        thread.DocumentId.Should().Be(document);
        thread.CreatedByUserId.Should().Be(_h.Member.Id);
        thread.Comments.Single().ViaAgent.Should().Be("Claude Code");
        _h.Stored(key).LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_role_narrows_the_scopes_on_the_next_call()
    {
        var documentId = await _h.Tools.DocumentAsync();
        var token = await _h.TokenAsync(_h.Member, ["read", "suggest", "apply"]);
        await using var client = await _h.ConnectAsync(token);
        (await client.CallToolAsync("create_project", new Dictionary<string, object?> { ["name"] = "One" })).IsError.Should().NotBe(true);

        _h.SetRole(_h.Member, WorkspaceRole.Viewer);

        var write = await client.CallToolAsync("create_project", new Dictionary<string, object?> { ["name"] = "Two" });
        write.IsError.Should().BeTrue();
        Text(write).Should().StartWith("insufficient-scope: ");
        var read = await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["documentId"] = documentId });
        read.IsError.Should().NotBe(true, "a Viewer's token still reads");
        _h.Tools.Live.Projects.Projects.Should().NotContain(p => p.Name == "Two");
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
