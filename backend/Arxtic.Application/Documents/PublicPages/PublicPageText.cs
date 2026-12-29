using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents.Embeds;

namespace Arxtic.Application.Documents.PublicPages;

/// <summary>
/// What a public page says, for the moderators who judge a report: a line for each block, with the words of diagrams,
/// whiteboards and sections from other documents, and each web link’s origin. Never copy bearer links or their query strings.
/// </summary>
public static class PublicPageText
{
    public static string Of(JsonElement content, IReadOnlyDictionary<string, PublicEmbedView> embeds)
    {
        var text = new StringBuilder();
        Add(content);
        return text.ToString().Trim();

        void Add(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray())
                    Add(child);
                return;
            }
            switch (Text(node, "type"))
            {
                case "text":
                    text.Append(Text(node, "text"));
                    foreach (var mark in Items(node, "marks").Where(m => Text(m, "type") == "link"))
                        if (Uri.TryCreate(Attribute(mark, "href"), UriKind.Absolute, out var link) &&
                            link.Scheme is "https" or "http" && link.UserInfo.Length == 0)
                            text.Append(" (").Append(link.GetLeftPart(UriPartial.Authority)).Append(')');
                    return;
                case "mention":
                    text.Append(Attribute(node, "label"));
                    return;
                case "hardBreak":
                    text.Append('\n');
                    return;
                case "image":
                    text.Append(Attribute(node, "alt"));
                    break;
                case "mermaid":
                    text.Append(Attribute(node, "source"));
                    break;
                case "whiteboard" when Attribute(node, "scene") is { } scene:
                    AddWhiteboard(scene);
                    break;
                case "sectionEmbed" when Attribute(node, "sectionId") is { } id && embeds.GetValueOrDefault(id)?.Content is { } embedded:
                    Add(embedded);
                    break;
                default:
                    foreach (var child in Items(node, "content"))
                        Add(child);
                    break;
            }
            if (text.Length > 0 && text[^1] != '\n')
                text.Append('\n');
        }

        void AddWhiteboard(string scene)
        {
            try
            {
                using var board = JsonDocument.Parse(scene);
                text.AppendJoin('\n', Items(board.RootElement, "items").Select(item => Text(item, "t")).Where(words => !string.IsNullOrWhiteSpace(words)));
            }
            catch (JsonException)
            {
                // Not a drawing that anybody sees.
            }
        }
    }

    private static string? Attribute(JsonElement node, string name) =>
        node.TryGetProperty("attrs", out var attributes) ? Text(attributes, name) : null;

    private static string? Text(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IEnumerable<JsonElement> Items(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];
}
