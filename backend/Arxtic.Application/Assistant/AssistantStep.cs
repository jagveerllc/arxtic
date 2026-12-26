using System.Text.Json;
using Arxtic.Application.Ai.Sections;

namespace Arxtic.Application.Assistant;

/// <summary>
/// The <c>assistant_step</c> JSON Schema (CONTRACTS C28.2): one flat object, because Gemini refuses <c>oneOf</c>; counts
/// and lengths are enforced by the loop. <c>args</c> names its keys, so strict structured outputs (OpenAI) can fill it.
/// <c>edits</c> are C8 edits, citing <c>{source, quote}</c>; an answer cites <c>{key, quote}</c>. The order of the
/// properties is the order a step is written in (Gemini keeps to it): <c>summary</c> comes before <c>answer</c>,
/// because a draft's answer step gives its title first.
/// </summary>
public static class AssistantStepSchema
{
    public const string Name = "assistant_step";

    public static readonly IReadOnlyList<string> Tools = ["read_document", "read_section", "list_sources", "read_source", "search"];

    public static JsonElement Schema { get; } = JsonDocument.Parse($$"""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["kind"],
          "properties": {
            "kind": { "type": "string", "enum": ["tool", "answer", "edits", "sections"] },
            "tool": { "type": "string", "enum": {{JsonSerializer.Serialize(Tools)}} },
            "args": {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "documentId": { "type": "string" },
                "sectionId": { "type": "string" },
                "sourceId": { "type": "string" },
                "query": { "type": "string" },
                "cursor": { "type": "string" }
              }
            },
            "summary": { "type": "string", "maxLength": {{BlockPatchSchema.MaxSummaryLength}} },
            "answer": { "type": "string" },
            "citations": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["key", "quote"],
                "properties": {
                  "key": { "type": "string" },
                  "quote": { "type": "string", "maxLength": {{BlockPatchSchema.MaxQuoteLength}} }
                }
              }
            },
            "edits": {{BlockPatchSchema.Schema.GetProperty("properties").GetProperty("edits").GetRawText()}},
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["title", "instruction", "mode", "blocks", "sources"],
                "properties": {
                  "title": { "type": "string" },
                  "instruction": { "type": "string" },
                  "mode": { "type": "string", "enum": ["KeepCurrent", "AddItems", "Watch"] },
                  "blocks": { "type": "array", "items": { "type": "string" } },
                  "sources": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": { "key": { "type": "string" }, "url": { "type": "string" } }
                    }
                  }
                }
              }
            }
          }
        }
        """).RootElement.Clone();
}

public sealed record StepArgs(string? DocumentId, string? SectionId, string? SourceId, string? Query, string? Cursor);

public sealed record StepCitation(string Key, string Quote);

public sealed record StepSectionSource(string? Key, string? Url);

public sealed record StepSection(string Title, string Instruction, string Mode, IReadOnlyList<string> Blocks, IReadOnlyList<StepSectionSource> Sources);

/// <summary>One step as the model wrote it (after the schema check).</summary>
public sealed record AssistantStep(
    string Kind,
    string? Tool,
    StepArgs Args,
    string? Answer,
    IReadOnlyList<StepCitation> Citations,
    string? Summary,
    IReadOnlyList<PatchEdit> Edits,
    IReadOnlyList<StepSection> Sections)
{
    public const string ToolKind = "tool";
    public const string AnswerKind = "answer";
    public const string EditsKind = "edits";
    public const string SectionsKind = "sections";

    /// <exception cref="FormatException">The JSON doesn't have the step's shape (an unknown edit op, say).</exception>
    public static AssistantStep FromJson(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw new FormatException("A step must be a JSON object.");
        var args = json.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
            ? new StepArgs(Text(a, "documentId"), Text(a, "sectionId"), Text(a, "sourceId"), Text(a, "query"), Text(a, "cursor"))
            : new StepArgs(null, null, null, null, null);
        var citations = new List<StepCitation>();
        if (json.TryGetProperty("citations", out var c) && c.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in c.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Text(item, "key") is { } key && Text(item, "quote") is { } quote)
                    citations.Add(new StepCitation(key, quote));
            }
        }
        var sections = new List<StepSection>();
        if (json.TryGetProperty("sections", out var s) && s.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in s.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var blocks = item.TryGetProperty("blocks", out var b) && b.ValueKind == JsonValueKind.Array
                    ? b.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];
                var sources = item.TryGetProperty("sources", out var src) && src.ValueKind == JsonValueKind.Array
                    ? src.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
                        .Select(x => new StepSectionSource(Text(x, "key"), Text(x, "url"))).ToList()
                    : [];
                sections.Add(new StepSection(Text(item, "title") ?? "", Text(item, "instruction") ?? "", Text(item, "mode") ?? "", blocks, sources));
            }
        }
        var edits = json.TryGetProperty("edits", out var e) && e.ValueKind == JsonValueKind.Array ? BlockPatch.FromJson(json).Edits : [];
        return new AssistantStep(
            Text(json, "kind") ?? "", Text(json, "tool"), args, Text(json, "answer"), citations, Text(json, "summary"), edits, sections);
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
