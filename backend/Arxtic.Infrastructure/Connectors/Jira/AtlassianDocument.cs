using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Arxtic.Infrastructure.Connectors.Jira;

/// <summary>
/// Atlassian Document Format (Jira Cloud's rich text, REST API 3) to plain text with light Markdown: headings as
/// <c>#</c>, list items as <c>-</c> or <c>1.</c>, tasks as <c>- [ ]</c>, quotes as <c>&gt;</c>, code in fences, table
/// rows as cells joined by <c>|</c>. Mentions, emoji, statuses, dates and smart links keep their visible text; media
/// and unknown nodes without content are left out, and unknown nodes with content are read through. Output stops at
/// the given length. Never throws on an unexpected shape.
/// </summary>
public static class AtlassianDocument
{
    /// <summary>The text of <paramref name="document"/>, at most <paramref name="maxChars"/> characters.</summary>
    public static string ToText(JsonElement document, int maxChars)
    {
        if (maxChars <= 0 || document.ValueKind != JsonValueKind.Object)
            return string.Empty;
        var writer = new Writer(maxChars);
        writer.Block(document, string.Empty);
        return writer.ToString();
    }

    private sealed class Writer(int maxChars)
    {
        private readonly StringBuilder _text = new();

        private bool Full => _text.Length >= maxChars;

        public override string ToString()
        {
            var text = _text.ToString().Trim();
            while (text.Contains("\n\n\n", StringComparison.Ordinal))
                text = text.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
            return text.Length <= maxChars ? text : text[..maxChars].TrimEnd();
        }

        public void Block(JsonElement node, string prefix)
        {
            if (Full || node.ValueKind != JsonValueKind.Object)
                return;
            switch (Type(node))
            {
                case "paragraph":
                    Line(prefix, Inline(node));
                    Gap(prefix);
                    break;
                case "heading":
                    var level = Attribute(node, "level") is { ValueKind: JsonValueKind.Number } l && l.TryGetInt32(out var n) ? Math.Clamp(n, 1, 6) : 1;
                    Line(prefix, $"{new string('#', level)} {Inline(node)}");
                    Gap(prefix);
                    break;
                case "bulletList":
                    foreach (var item in Content(node))
                        ListItem(item, prefix, "- ");
                    Gap(prefix);
                    break;
                case "orderedList":
                    var number = Attribute(node, "order") is { ValueKind: JsonValueKind.Number } o && o.TryGetInt32(out var start) ? start : 1;
                    foreach (var item in Content(node))
                        ListItem(item, prefix, $"{number++}. ");
                    Gap(prefix);
                    break;
                case "taskList":
                    foreach (var item in Content(node))
                    {
                        if (Type(item) == "taskList")
                        {
                            Block(item, prefix + "  ");
                            continue;
                        }
                        var done = Attribute(item, "state") is { ValueKind: JsonValueKind.String } s && s.GetString() == "DONE";
                        Line(prefix, (done ? "- [x] " : "- [ ] ") + Inline(item));
                    }
                    Gap(prefix);
                    break;
                case "decisionList":
                    foreach (var item in Content(node))
                        Line(prefix, "- " + Inline(item));
                    Gap(prefix);
                    break;
                case "codeBlock":
                    Line(prefix, "```");
                    foreach (var line in Inline(node).Split('\n'))
                        Line(prefix, line);
                    Line(prefix, "```");
                    Gap(prefix);
                    break;
                case "blockquote":
                    foreach (var child in Content(node))
                        Block(child, prefix + "> ");
                    Gap(prefix);
                    break;
                case "rule":
                    Line(prefix, "---");
                    Gap(prefix);
                    break;
                case "table":
                    foreach (var row in Content(node))
                        Line(prefix, string.Join(" | ", Content(row).Select(cell => Cell(cell))));
                    Gap(prefix);
                    break;
                case "expand" or "nestedExpand":
                    if (Attribute(node, "title") is { ValueKind: JsonValueKind.String } title && title.GetString() is { Length: > 0 } heading)
                        Line(prefix, heading);
                    foreach (var child in Content(node))
                        Block(child, prefix);
                    break;
                case "blockCard" or "embedCard":
                    if (Attribute(node, "url") is { ValueKind: JsonValueKind.String } url)
                    {
                        Line(prefix, url.GetString() ?? string.Empty);
                        Gap(prefix);
                    }
                    break;
                case "mediaSingle" or "mediaGroup" or "media" or "mediaInline":
                    break;
                default:
                    // doc, panel, layouts, extensions and anything newer: their content, block by block.
                    if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var child in content.EnumerateArray())
                        {
                            if (IsInline(child))
                            {
                                Line(prefix, Inline(node));
                                Gap(prefix);
                                break;
                            }
                            Block(child, prefix);
                        }
                    }
                    break;
            }
        }

        private void ListItem(JsonElement item, string prefix, string marker)
        {
            var first = true;
            foreach (var child in Content(item))
            {
                if (Full)
                    return;
                if (first && Type(child) == "paragraph")
                    Line(prefix, marker + Inline(child));
                else if (Type(child) is "bulletList" or "orderedList" or "taskList")
                    Block(child, prefix + new string(' ', marker.Length));
                else
                {
                    if (first)
                        Line(prefix, marker.TrimEnd());
                    Block(child, prefix + new string(' ', marker.Length));
                }
                first = false;
            }
        }

        /// <summary>A table cell's text on one line.</summary>
        private string Cell(JsonElement cell)
        {
            IEnumerable<string> parts = Content(cell).Any(IsInline) ? [Inline(cell)] : Content(cell).Select(Inline);
            return string.Join(' ', parts).Replace('\n', ' ').Replace("|", "\\|", StringComparison.Ordinal).Trim();
        }

        /// <summary>The visible text of a node's inline content, newlines for hard breaks.</summary>
        private string Inline(JsonElement node)
        {
            var text = new StringBuilder();
            AppendInline(node, text, maxChars);
            return text.ToString();
        }

        private static void AppendInline(JsonElement node, StringBuilder text, int maxChars)
        {
            foreach (var child in Content(node))
            {
                if (text.Length >= maxChars)
                    return;
                switch (Type(child))
                {
                    case "text":
                        if (child.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
                            text.Append(value.GetString());
                        break;
                    case "hardBreak":
                        text.Append('\n');
                        break;
                    case "mention" or "status":
                        AppendAttribute(child, "text", text);
                        break;
                    case "emoji":
                        if (!AppendAttribute(child, "text", text))
                            AppendAttribute(child, "shortName", text);
                        break;
                    case "inlineCard":
                        AppendAttribute(child, "url", text);
                        break;
                    case "date":
                        if (Attribute(child, "timestamp") is { ValueKind: JsonValueKind.String } stamp
                            && long.TryParse(stamp.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                            && ms is >= 0 and <= 253_402_300_799_999)
                            text.Append(DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        break;
                    case "mediaInline" or "placeholder":
                        break;
                    default:
                        AppendInline(child, text, maxChars);
                        break;
                }
            }
        }

        private static bool AppendAttribute(JsonElement node, string name, StringBuilder text)
        {
            if (Attribute(node, name) is not { ValueKind: JsonValueKind.String } value || value.GetString() is not { Length: > 0 } s)
                return false;
            text.Append(s);
            return true;
        }

        private void Line(string prefix, string text)
        {
            if (Full)
                return;
            foreach (var line in text.Split('\n'))
                _text.Append(prefix).Append(line.TrimEnd()).Append('\n');
        }

        /// <summary>A blank line after a top-level block; blocks inside lists and quotes stay together.</summary>
        private void Gap(string prefix)
        {
            if (prefix.Length == 0 && !Full)
                _text.Append('\n');
        }

        private static readonly HashSet<string> InlineTypes =
            ["text", "hardBreak", "mention", "emoji", "inlineCard", "date", "status", "mediaInline", "placeholder"];

        private static bool IsInline(JsonElement node) => InlineTypes.Contains(Type(node) ?? string.Empty);

        private static string? Type(JsonElement node) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;

        private static JsonElement? Attribute(JsonElement node, string name) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object
            && attrs.TryGetProperty(name, out var value)
                ? value
                : null;

        private static IEnumerable<JsonElement> Content(JsonElement node) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                ? content.EnumerateArray()
                : [];
    }
}
