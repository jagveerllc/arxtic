using System.Text.Json;
using Arxtic.Application.Tools;

namespace Arxtic.Tests.Agents;

/// <summary>
/// A test tool that changes something (Suggest), for the MCP tests: it checks the scope as
/// <see cref="ArxticTool{TInput}"/> does and records each caller in <see cref="Calls"/>.
/// </summary>
public sealed class FakeWriteTool(FakeWriteTool.Recorder recorder) : IArxticTool
{
    public const string ToolName = "test_write";

    public sealed class Recorder
    {
        public List<ToolCaller> Calls { get; } = [];
    }

    public string Name => ToolName;
    public string Description => "Test only: a tool that needs the suggest scope.";
    public ToolScope Scope => ToolScope.Suggest;
    public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone();
    public JsonElement OutputSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""").RootElement.Clone();

    public Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken)
    {
        if (!caller.Scopes.HasFlag(Scope))
            throw new ToolException(ToolErrors.InsufficientScope, $"{Name} needs the suggest scope.");
        lock (recorder.Calls)
            recorder.Calls.Add(caller);
        return Task.FromResult(new ToolResult(JsonSerializer.SerializeToElement(new { ok = true }), "ok"));
    }
}
