using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Documents.Versions;

/// <summary>
/// The accepted view (CONTRACTS C3) of a stored document's ProseMirror JSON, as doc-core's <c>acceptedView</c> reads
/// it: the document with every pending suggestion rejected. Text with a <c>suggestionInsert</c> mark, nodes (blocks
/// and inline atoms) whose <c>suggestion</c> inserts them, and list items and table rows that are wholly a pending
/// insertion are dropped; <c>suggestionDelete</c> text and nodes a suggestion deletes stay, unmarked. A container left
/// empty gets a paragraph, and a section whose ID isn't a UUID gives up its blocks. Viewers get versions this way, so
/// what their browser receives holds no pending suggestion's text.
/// </summary>
public static partial class AcceptedContent
{
    private static readonly HashSet<string> ItemTypes = ["listItem", "taskItem", "tableRow"];

    public static JsonElement Of(JsonElement document)
    {
        var root = JsonNode.Parse(document.GetRawText()) as JsonObject ?? new JsonObject { ["type"] = "doc" };
        var content = new JsonArray();
        foreach (var child in Accepted(root["content"] as JsonArray))
        {
            // A section whose ID isn't a UUID isn't a section: its blocks are plain blocks (as repairDoc reads it).
            if (Type(child) == "liveSection" && !IsUuid((child["attrs"] as JsonObject)?["sectionId"]))
            {
                foreach (var block in Children(child))
                    content.Add(block.DeepClone());
            }
            else
                content.Add(child);
        }
        root["content"] = content.Count > 0 ? content : Filled("doc");
        return JsonSerializer.SerializeToElement(root);
    }

    private static List<JsonObject> Accepted(JsonArray? nodes)
    {
        var output = new List<JsonObject>();
        foreach (var node in nodes?.OfType<JsonObject>() ?? [])
        {
            if (AcceptedNode(node) is { } kept)
                output.Add(kept);
        }
        return output;
    }

    private static JsonObject? AcceptedNode(JsonObject node)
    {
        var copy = (JsonObject)node.DeepClone();
        if (Type(copy) == "text")
        {
            var marks = copy["marks"] as JsonArray;
            if (marks?.OfType<JsonObject>().Any(m => Type(m) == "suggestionInsert") == true)
                return null;
            if (marks is not null)
            {
                foreach (var mark in marks.OfType<JsonObject>().Where(m => Type(m) == "suggestionDelete").ToList())
                    marks.Remove(mark);
            }
            return copy;
        }

        var suggestion = Suggestion(copy);
        if (suggestion == "insert" || IsPendingInsertedItem(copy))
            return null;
        if (suggestion is not null && copy["attrs"] is JsonObject attrs)
            attrs["suggestion"] = null;
        if (copy["content"] is JsonArray content)
        {
            var kept = new JsonArray(Accepted(content).Cast<JsonNode?>().ToArray());
            // A container left without content (all of it was a pending insertion) gets its default content.
            copy["content"] = kept.Count == 0 && content.Count > 0 && !IsTextblock(Type(copy)) ? Filled(Type(copy)) : kept;
        }
        return copy;
    }

    /// <summary>A list item or table row whose whole inline content is a pending insertion.</summary>
    private static bool IsPendingInsertedItem(JsonObject node)
    {
        if (!ItemTypes.Contains(Type(node) ?? ""))
            return false;
        var inline = Inline(node).ToList();
        return inline.Count > 0 && inline.All(n => Type(n) == "text"
            ? (n["marks"] as JsonArray)?.OfType<JsonObject>().Any(m => Type(m) == "suggestionInsert") == true
            : Suggestion(n) == "insert");
    }

    /// <summary>Text and inline atoms (mentions, line breaks) under a node.</summary>
    private static IEnumerable<JsonObject> Inline(JsonObject node)
    {
        foreach (var child in Children(node))
        {
            if (Type(child) is "text" or "mention" or "hardBreak")
                yield return child;
            else
            {
                foreach (var inner in Inline(child))
                    yield return inner;
            }
        }
    }

    /// <summary>The op of a node's <c>suggestion</c> attribute, when it is a valid one (C2): <c>insert</c> or <c>delete</c>.</summary>
    private static string? Suggestion(JsonObject node) =>
        (node["attrs"] as JsonObject)?["suggestion"] is JsonObject s && IsUuid(s["id"]) &&
        s["op"] is JsonValue op && op.TryGetValue<string>(out var value) && value is "insert" or "delete"
            ? value
            : null;

    private static IEnumerable<JsonObject> Children(JsonObject node) => (node["content"] as JsonArray)?.OfType<JsonObject>() ?? [];

    private static string? Type(JsonObject node) =>
        node["type"] is JsonValue type && type.TryGetValue<string>(out var value) ? value : null;

    private static bool IsTextblock(string? type) => type is "paragraph" or "heading" or "codeBlock" or "detailsSummary";

    /// <summary>The smallest valid content of a container (as the schema's <c>createAndFill</c> gives it).</summary>
    private static JsonArray Filled(string? type)
    {
        static JsonObject Node(string name, params JsonNode[] content) =>
            content.Length == 0 ? new JsonObject { ["type"] = name } : new JsonObject { ["type"] = name, ["content"] = new JsonArray(content) };
        return type switch
        {
            "bulletList" or "orderedList" => [Node("listItem", Node("paragraph"))],
            "taskList" => [Node("taskItem", Node("paragraph"))],
            // A table's rows need no cells, so its default is one empty row, as doc-core's createAndFill gives it.
            "table" => [Node("tableRow")],
            "tableRow" => [],
            "details" => [Node("detailsSummary"), Node("detailsContent", Node("paragraph"))],
            _ => [Node("paragraph")]
        };
    }

    private static bool IsUuid(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) && Uuid().IsMatch(text);

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex Uuid();
}
