using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Tools;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Tools;

/// <summary>
/// The tools' schemas (CONTRACTS C26), pinned by a snapshot so a change to a tool's interface is deliberate, and what
/// each client lists.
/// </summary>
public sealed class ToolSchemaTests : IAsyncLifetime
{
    private ToolsHarness _tools = null!;

    public Task InitializeAsync()
    {
        _tools = new ToolsHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _tools.DisposeAsync();

    [Fact]
    public void Tools_are_named_described_and_scoped()
    {
        var mcp = _tools.Tools(ToolClient.Mcp);
        mcp.Select(t => t.Name).Should().OnlyHaveUniqueItems();
        foreach (var tool in mcp.Concat(_tools.Tools(ToolClient.Assistant)))
        {
            tool.Name.Should().MatchRegex("^[a-z]+(_[a-z]+)*$");
            tool.Description.Should().NotBeNullOrWhiteSpace();
            tool.Description.Length.Should().BeLessThan(1024);
            // Exactly one scope.
            ((int)tool.Scope & ((int)tool.Scope - 1)).Should().Be(0, tool.Name);
            tool.Scope.Should().NotBe(ToolScope.None);
        }
    }

    [Fact]
    public void The_assistant_gets_the_read_tools_and_read_source_and_mcp_everything_but_read_source()
    {
        var assistant = _tools.Tools(ToolClient.Assistant);
        assistant.Should().OnlyContain(t => t.Scope == ToolScope.Read);
        assistant.Select(t => t.Name).Should().Contain(["read_document", "search", "read_source", "list_sources"]);
        _tools.Tools(ToolClient.Mcp).Select(t => t.Name).Should().NotContain("read_source")
            .And.Contain(["list_projects", "search", "list_documents", "read_document", "list_suggestions", "list_comments", "section_status"]);
    }

    [Fact]
    public void The_schemas_match_their_snapshot()
    {
        var snapshot = new JsonArray(_tools.Tools(ToolClient.Mcp).Concat(_tools.Tools(ToolClient.Assistant)).DistinctBy(t => t.Name)
            .Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name,
                ["scope"] = t.Scope.ToString(),
                ["clients"] = new JsonArray(t.Clients.Select(c => (JsonNode)JsonValue.Create(c.ToString())!).ToArray()),
                ["description"] = t.Description,
                ["inputSchema"] = JsonNode.Parse(t.InputSchema.GetRawText()),
                ["outputSchema"] = JsonNode.Parse(t.OutputSchema.GetRawText())
            }).ToArray());
        var actual = snapshot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var path = SnapshotPath();
        if (Environment.GetEnvironmentVariable("ARXTIC_UPDATE_TOOL_SCHEMAS") == "1")
            File.WriteAllText(path, actual);
        File.Exists(path).Should().BeTrue("the snapshot is written with ARXTIC_UPDATE_TOOL_SCHEMAS=1");
        actual.Should().Be(File.ReadAllText(path),
            "a tool's interface changes on purpose: run the tests with ARXTIC_UPDATE_TOOL_SCHEMAS=1 and commit the snapshot");
    }

    private static string SnapshotPath([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "Fixtures", "tool-schemas.json");
}
