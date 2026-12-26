namespace Arxtic.Application.Tools;

/// <summary>
/// The registered tools (CONTRACTS C26), in the order they were registered. MCP lists every tool made for it; the
/// assistant only the Read tools and its own <c>read_source</c> (C28.3).
/// </summary>
public sealed class ToolRegistry : IToolRegistry
{
    private readonly IReadOnlyList<IArxticTool> _tools;

    public ToolRegistry(IEnumerable<IArxticTool> tools)
    {
        _tools = tools.ToList();
        var duplicate = _tools.GroupBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Two tools are named {duplicate.Key}.");
        var unsafeForAssistant = _tools.FirstOrDefault(t => t.Clients.Contains(ToolClient.Assistant) && t.Scope != ToolScope.Read);
        if (unsafeForAssistant is not null)
            throw new InvalidOperationException($"The assistant only reads, but {unsafeForAssistant.Name} needs {unsafeForAssistant.Scope}.");
    }

    public IReadOnlyList<IArxticTool> For(ToolClient client) => _tools.Where(t => t.Clients.Contains(client)).ToList();

    public IArxticTool? Find(string name) => _tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
}
