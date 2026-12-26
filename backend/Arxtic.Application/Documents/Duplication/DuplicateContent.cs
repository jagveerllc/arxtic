using System.Text.Json;
using System.Text.Json.Nodes;

namespace Arxtic.Application.Documents.Duplication;

/// <summary>
/// What a document's reader view refers to that a duplicate has to carry over (CONTRACTS C12): its live sections' IDs
/// (top-level <c>liveSection</c> nodes, in order), the files its images show, and the people it mentions.
/// </summary>
public sealed record DuplicateReferences(IReadOnlyList<Guid> SectionIds, IReadOnlyList<Guid> FileIds, IReadOnlyList<Guid> MentionedUserIds);

/// <summary>
/// The ProseMirror JSON of a duplicate (CONTRACTS C12), made from the original's reader view (the accepted text without
/// comment marks): each live section the copy recreates gets its copy's ID, and any other <c>liveSection</c> node is
/// unwrapped (its blocks stay, as plain blocks); an embed or live value of a recreated section shows the copy's; an image whose file was
/// copied shows the copy. Block IDs are kept, so links within the document still work. Everything else is left as it is:
/// the collab service repairs the content as it would any other (C3).
/// </summary>
public static class DuplicateContent
{
    /// <summary>
    /// The deepest node visited; deeper content is left as it is. doc-core nests at most 64 levels, each an object and
    /// its <c>content</c> array.
    /// </summary>
    public const int MaxDepth = 256;

    /// <summary>JSON nesting allowed both ways, as for the collab service's own answers.</summary>
    private const int MaxJsonDepth = 512;

    private static readonly JsonNodeOptions NodeOptions = new();
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = MaxJsonDepth };
    private static readonly JsonSerializerOptions WriteOptions = new() { MaxDepth = MaxJsonDepth };

    public static DuplicateReferences Read(JsonElement document)
    {
        var sections = new List<Guid>();
        var files = new List<Guid>();
        var people = new List<Guid>();
        if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("content", out var top) && top.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in top.EnumerateArray())
            {
                if (TypeOf(block) == "liveSection" && GuidAttr(block, "sectionId") is { } sectionId && !sections.Contains(sectionId))
                    sections.Add(sectionId);
            }
        }
        Walk(document, 0, node =>
        {
            switch (TypeOf(node))
            {
                case "image" when GuidAttr(node, "fileId") is { } fileId && !files.Contains(fileId):
                    files.Add(fileId);
                    break;
                case "mention" when (StringAttr(node, "kind") ?? "user") == "user" && GuidAttr(node, "id") is { } userId && !people.Contains(userId):
                    people.Add(userId);
                    break;
            }
        });
        return new DuplicateReferences(sections, files, people);
    }

    /// <param name="sections">Each recreated section's ID, to its copy's.</param>
    /// <param name="files">Each copied file's ID, to its copy's.</param>
    public static JsonElement Rewrite(JsonElement document, IReadOnlyDictionary<Guid, Guid> sections, IReadOnlyDictionary<Guid, Guid> files)
    {
        var root = JsonNode.Parse(document.GetRawText(), NodeOptions, DocumentOptions) as JsonObject ?? new JsonObject { ["type"] = "doc" };
        if (root["content"] is JsonArray top)
        {
            var content = new JsonArray();
            foreach (var block in top.ToList())
            {
                top.Remove(block);
                if (block is JsonObject { } node && Type(node) == "liveSection")
                {
                    if (GuidAttr(node, "sectionId") is { } id && sections.TryGetValue(id, out var copy))
                        SetAttr(node, "sectionId", copy.ToString("D"));
                    else
                    {
                        // A section the copy doesn't recreate: its blocks stay, as plain blocks.
                        foreach (var child in (node["content"] as JsonArray)?.ToList() ?? [])
                        {
                            ((JsonArray)node["content"]!).Remove(child);
                            content.Add(child);
                        }
                        continue;
                    }
                }
                content.Add(block);
            }
            root["content"] = content;
        }
        Visit(root, 0, node =>
        {
            switch (Type(node))
            {
                case "sectionEmbed" when GuidAttr(node, "sectionId") is { } id && sections.TryGetValue(id, out var copy):
                    SetAttr(node, "sectionId", copy.ToString("D"));
                    break;
                case "mention" when StringAttr(node, "kind") == "value" && GuidAttr(node, "id") is { } id && sections.TryGetValue(id, out var copy):
                    SetAttr(node, "id", copy.ToString("D"));
                    break;
                case "image" when GuidAttr(node, "fileId") is { } fileId && files.TryGetValue(fileId, out var copy):
                    SetAttr(node, "fileId", copy.ToString("D"));
                    break;
            }
        });
        return JsonSerializer.SerializeToElement(root, WriteOptions);
    }

    private static void Walk(JsonElement node, int depth, Action<JsonElement> visit)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object)
            return;
        visit(node);
        if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in content.EnumerateArray())
                Walk(child, depth + 1, visit);
        }
    }

    private static void Visit(JsonObject node, int depth, Action<JsonObject> visit)
    {
        if (depth > MaxDepth)
            return;
        visit(node);
        if (node["content"] is JsonArray content)
        {
            foreach (var child in content.OfType<JsonObject>())
                Visit(child, depth + 1, visit);
        }
    }

    private static string? TypeOf(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static string? Type(JsonObject node) => node["type"] is JsonValue value && value.TryGetValue<string>(out var type) ? type : null;

    private static string? StringAttr(JsonElement node, string name) =>
        node.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object &&
        attrs.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Guid? GuidAttr(JsonElement node, string name) =>
        StringAttr(node, name) is { } text && Guid.TryParseExact(text, "D", out var id) ? id : null;

    private static string? StringAttr(JsonObject node, string name) =>
        node["attrs"] is JsonObject attrs && attrs[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static Guid? GuidAttr(JsonObject node, string name) =>
        StringAttr(node, name) is { } text && Guid.TryParseExact(text, "D", out var id) ? id : null;

    private static void SetAttr(JsonObject node, string name, string value)
    {
        if (node["attrs"] is not JsonObject attrs)
            node["attrs"] = attrs = new JsonObject();
        attrs[name] = value;
    }
}
