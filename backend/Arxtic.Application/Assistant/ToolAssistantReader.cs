using System.Text.Json;
using Arxtic.Application.Tools;

namespace Arxtic.Application.Assistant;

/// <summary>
/// The assistant's reads through the tool layer (C26), as the person: the Read tools plus <c>read_source</c>
/// (<see cref="IToolRegistry.For"/> with <see cref="ToolClient.Assistant"/>), so the API's own access checks,
/// accepted views and bounds apply. Only tools listed for the assistant can run; anything else is refused here too.
/// </summary>
public sealed class ToolAssistantReader(IToolRegistry registry, ToolCaller caller) : IAssistantReader
{
    /// <summary>Blocks asked for per page; the loop cuts a page further to its budget.</summary>
    public const int PageBlocks = 100;

    public async Task<AssistantDocumentPage> ReadDocumentAsync(Guid documentId, string? fromBlock, CancellationToken cancellationToken)
    {
        var json = await CallAsync("read_document", new { documentId, fromBlock, maxBlocks = PageBlocks }, cancellationToken);
        return new AssistantDocumentPage(
            json.GetProperty("id").GetGuid(),
            json.GetProperty("title").GetString() ?? "",
            Blocks(json.GetProperty("blocks")),
            json.GetProperty("sections").EnumerateArray()
                .Select(s => new AssistantLiveSection(s.GetProperty("sectionId").GetGuid(), Text(s, "title"), Text(s, "mode"), Text(s, "state"))).ToList(),
            json.GetProperty("nextCursor").ValueKind == JsonValueKind.String ? json.GetProperty("nextCursor").GetString() : null);
    }

    public async Task<AssistantSectionInfo> ReadSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken)
    {
        var status = await CallAsync("section_status", new { sectionId }, cancellationToken);
        var section = status.GetProperty("section");
        if (section.GetProperty("documentId").GetGuid() != documentId)
            throw new ToolException(ToolErrors.NotFound, "That live section isn't in this document.");
        // Its blocks: the first page of the document that holds them.
        var blocks = new List<AssistantBlock>();
        string? from = null;
        for (var page = 0; page < 5; page++)
        {
            var json = await CallAsync("read_document", new { documentId, fromBlock = from, maxBlocks = 500 }, cancellationToken);
            var all = Blocks(json.GetProperty("blocks"));
            blocks.AddRange(all.Where(b => b.SectionId == sectionId));
            from = json.GetProperty("nextCursor").ValueKind == JsonValueKind.String ? json.GetProperty("nextCursor").GetString() : null;
            if (from is null || (blocks.Count > 0 && all.Count > 0 && all[^1].SectionId != sectionId))
                break;
        }
        return new AssistantSectionInfo(
            sectionId, Text(section, "title"), Text(section, "instruction"), Text(section, "mode"), Text(section, "state"),
            section.GetProperty("inputs").EnumerateArray().Select(i => i.GetRawText()).ToList(),
            status.GetProperty("runs").EnumerateArray().Select(r => r.GetRawText()).ToList(),
            blocks);
    }

    public async Task<IReadOnlyList<AssistantSourceInfo>> ListSourcesAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var json = await CallAsync("list_sources", new { documentId }, cancellationToken);
        return json.GetProperty("sources").EnumerateArray()
            .Select(s => new AssistantSourceInfo(s.GetProperty("id").GetGuid(), Text(s, "name"), Text(s, "connector"), NullableText(s, "url")))
            .ToList();
    }

    public Task<AssistantSourcePart> ReadSourceAsync(Guid documentId, Guid sourceId, string? cursor, int maxChars, CancellationToken cancellationToken) =>
        ReadSourceAsync(documentId, sourceId, cursor, maxChars, null, cancellationToken);

    public async Task<AssistantSourcePart> ReadSourceAsync(
        Guid documentId, Guid sourceId, string? cursor, int maxChars, string? query, CancellationToken cancellationToken)
    {
        var json = await CallAsync("read_source",
            new { documentId, sourceId, cursor, maxChars = Math.Clamp(maxChars, 1000, ReadSourceTool.MaxCharsLimit), query = Retrieval.RetrievalQuery.Cut(query) },
            cancellationToken);
        var source = json.GetProperty("source");
        return new AssistantSourcePart(
            source.GetProperty("id").GetGuid(), Text(source, "name"), NullableText(source, "url"),
            json.GetProperty("fetchedAt").ValueKind == JsonValueKind.String ? json.GetProperty("fetchedAt").GetDateTimeOffset() : null,
            Text(json, "text"), NullableText(json, "nextCursor"));
    }

    public async Task<IReadOnlyList<AssistantSearchHit>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var json = await CallAsync("search", new { query, limit }, cancellationToken);
        return json.GetProperty("hits").EnumerateArray()
            .Select(h => new AssistantSearchHit(h.GetProperty("documentId").GetGuid(), Text(h, "title"), Text(h, "snippet"))).ToList();
    }

    private async Task<JsonElement> CallAsync(string name, object input, CancellationToken cancellationToken)
    {
        var tool = registry.For(ToolClient.Assistant).FirstOrDefault(t => t.Name == name)
                   ?? throw new ToolException(ToolErrors.NotFound, $"The assistant has no tool {name}.");
        var result = await tool.InvokeAsync(caller, JsonSerializer.SerializeToElement(input, ArxticTool<object>.Json), cancellationToken);
        return result.Structured;
    }

    private static List<AssistantBlock> Blocks(JsonElement blocks) =>
        blocks.EnumerateArray().Select(b => new AssistantBlock(
            Text(b, "id"), Text(b, "type"),
            b.GetProperty("sectionId").ValueKind == JsonValueKind.String ? b.GetProperty("sectionId").GetGuid() : null,
            Text(b, "markdown"), Text(b, "hash"))).ToList();

    private static string Text(JsonElement element, string property) => NullableText(element, property) ?? "";

    private static string? NullableText(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
