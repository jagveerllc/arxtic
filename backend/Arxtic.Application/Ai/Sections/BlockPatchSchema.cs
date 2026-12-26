using System.Text.Json;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// The block patch JSON Schema (CONTRACTS C8): the single source for every provider. Each client
/// adapts it to its provider's structured output (for example, OpenAI strict mode makes <c>markdown</c> nullable).
/// </summary>
public static class BlockPatchSchema
{
    public const string Name = "block_patch";
    public const int MaxSummaryLength = 300;
    public const int MaxQuoteLength = 500;
    public const int MaxEdits = 40;

    private static readonly string Quotes = $$"""
        {
          "type": "array",
          "items": {
            "type": "object",
            "additionalProperties": false,
            "required": ["source", "quote"],
            "properties": {
              "source": { "type": "string" },
              "quote": { "type": "string", "maxLength": {{MaxQuoteLength}} }
            }
          }
        }
        """;

    public static JsonElement Schema { get; } = JsonDocument.Parse($$"""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["changed", "summary", "edits"],
          "properties": {
            "changed": { "type": "boolean" },
            "summary": { "type": "string", "maxLength": {{MaxSummaryLength}} },
            "edits": {
              "type": "array",
              "maxItems": {{MaxEdits}},
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["op", "block", "citations"],
                "properties": {
                  "op": { "type": "string", "enum": ["replace", "insert_after", "insert_before", "delete"] },
                  "block": { "type": "string" },
                  "markdown": { "type": "string" },
                  "citations": {{Quotes}},
                  "disagrees": {{Quotes}}
                }
              }
            }
          }
        }
        """).RootElement.Clone();
}
