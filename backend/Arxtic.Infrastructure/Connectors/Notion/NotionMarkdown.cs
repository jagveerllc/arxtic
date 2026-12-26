using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>A block as read, with the children read under it (none when it has none, or they weren't read).</summary>
public sealed record NotionBlock(JsonElement Json, IReadOnlyList<NotionBlock> Children)
{
    public string Type => NotionApi.String(Json, "type") ?? string.Empty;

    /// <summary>The block's own object (<c>Json[type]</c>), or an empty element.</summary>
    public JsonElement Body => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty(Type, out var body) ? body : default;
}

/// <summary>
/// Notion's blocks, rich text and property values as Markdown and text (CONTRACTS C37.3).
/// <list type="bullet">
/// <item>Headings, paragraphs, bulleted, numbered and to-do lists (children indented under their item), toggles (their
/// text, then their children), quotes and callouts (as quotes), code (fenced, with its language), dividers, equations,
/// tables, the titles of child pages and databases, and bookmarks, embeds and link previews as links.</item>
/// <item>Rich text annotations become Markdown marks (bold, italic, strikethrough, code); underline and colours have
/// none. Links keep only <c>http</c>, <c>https</c> and <c>mailto</c> destinations.</item>
/// <item>Images, files, PDFs, video and audio are left out: their URLs are signed and expire.</item>
/// </list>
/// </summary>
public static class NotionMarkdown
{
    /// <summary>The longest table cell or property value kept, in characters.</summary>
    public const int MaxCellChars = 300;

    private static readonly HashSet<string> ListTypes = ["bulleted_list_item", "numbered_list_item", "to_do"];

    /// <summary>The blocks as Markdown, blank lines between blocks and single breaks between list items.</summary>
    public static string Blocks(IReadOnlyList<NotionBlock> blocks)
    {
        var chunks = new List<(string Text, bool ListItem)>();
        Render(blocks, "", chunks);
        var builder = new StringBuilder();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0)
                builder.Append(chunks[i - 1].ListItem && chunks[i].ListItem ? "\n" : "\n\n");
            builder.Append(chunks[i].Text);
        }
        return builder.ToString();
    }

    private static void Render(IReadOnlyList<NotionBlock> blocks, string indent, List<(string, bool)> chunks)
    {
        var number = 0;
        foreach (var block in blocks)
        {
            var type = block.Type;
            var body = block.Body;
            if (type == "numbered_list_item")
                number = number == 0 && Int(body, "list_start_index") is int start && start > 0 ? start : number + 1;
            else
                number = 0;

            if (ListTypes.Contains(type))
            {
                var marker = type switch
                {
                    "numbered_list_item" => $"{number.ToString(CultureInfo.InvariantCulture)}. ",
                    "to_do" => Bool(body, "checked") ? "- [x] " : "- [ ] ",
                    _ => "- "
                };
                var item = new StringBuilder(Indent(marker + RichText(Rich(body)), indent, new string(' ', marker.Length)));
                if (block.Children.Count > 0)
                {
                    var nested = new List<(string, bool)>();
                    Render(block.Children, indent + new string(' ', type == "to_do" ? 2 : marker.Length), nested);
                    foreach (var (text, listItem) in nested)
                        item.Append(listItem ? "\n" : "\n\n").Append(text);
                }
                chunks.Add((item.ToString(), true));
                continue;
            }

            if (Own(block) is { Length: > 0 } own)
                chunks.Add((Indent(own, indent, ""), false));
            if (type is not ("table" or "child_page" or "child_database") && block.Children.Count > 0)
                Render(block.Children, indent, chunks);
        }
    }

    /// <summary>A block's own Markdown (without its children), or null when it shows nothing.</summary>
    private static string? Own(NotionBlock block)
    {
        var body = block.Body;
        switch (block.Type)
        {
            case "paragraph":
            case "toggle":
            case "template":
                return RichText(Rich(body)) is { Length: > 0 } text ? text : null;
            case "heading_1":
            case "heading_2":
            case "heading_3":
            case "heading_4":
                return RichText(Rich(body)) is { Length: > 0 } heading
                    ? new string('#', block.Type[^1] - '0') + " " + heading.Replace('\n', ' ')
                    : null;
            case "quote":
                return RichText(Rich(body)) is { Length: > 0 } quote ? Quote(quote) : null;
            case "callout":
                var icon = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("icon", out var i) && NotionApi.String(i, "type") == "emoji"
                    ? NotionApi.String(i, "emoji")
                    : null;
                var callout = RichText(Rich(body));
                return callout.Length == 0 ? null : Quote(string.IsNullOrEmpty(icon) ? callout : $"{icon} {callout}");
            case "code":
                return Code(PlainText(Rich(body)), NotionApi.String(body, "language"));
            case "divider":
                return "---";
            case "equation":
                return NotionApi.String(body, "expression") is { Length: > 0 } expression ? $"$$\n{expression}\n$$" : null;
            case "table":
                return Table(block);
            case "child_page":
                return NotionApi.String(body, "title") is { } page ? $"Page: {NotionApi.OneLine(page)}" : null;
            case "child_database":
                return NotionApi.String(body, "title") is { } database ? $"Database: {NotionApi.OneLine(database)}" : null;
            case "bookmark":
            case "embed":
            case "link_preview":
                if (SafeUrl(NotionApi.String(body, "url")) is not { } url)
                    return null;
                var caption = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("caption", out var c) ? PlainText(c) : "";
                return $"[{EscapeLinkText(string.IsNullOrWhiteSpace(caption) ? url : NotionApi.OneLine(caption))}]({Destination(url)})";
            case "meeting_notes":
            case "transcription":
                var title = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("title", out var t)
                    ? t.ValueKind == JsonValueKind.Array ? PlainText(t) : t.ValueKind == JsonValueKind.String ? t.GetString() : null
                    : null;
                return string.IsNullOrWhiteSpace(title) ? null : $"Meeting notes: {NotionApi.OneLine(title)}";
            case "image":
            case "video":
            case "audio":
            case "file":
            case "pdf":
            case "breadcrumb":
            case "table_of_contents":
            case "column_list":
            case "column":
            case "synced_block":
            case "tab":
            case "link_to_page":
            case "unsupported":
                return null;
            default:
                // A type this version doesn't list: its text, when it has some.
                return RichText(Rich(body)) is { Length: > 0 } other ? other : null;
        }
    }

    private static string? Table(NotionBlock table)
    {
        var rows = table.Children
            .Where(r => r.Type == "table_row")
            .Select(r => r.Body.ValueKind == JsonValueKind.Object && r.Body.TryGetProperty("cells", out var cells) && cells.ValueKind == JsonValueKind.Array
                ? cells.EnumerateArray().Select(cell => Cell(RichText(cell))).ToList()
                : [])
            .ToList();
        if (rows.Count == 0)
            return null;
        var width = Math.Max(1, Math.Max(Int(table.Body, "table_width") ?? 0, rows.Max(r => r.Count)));
        var builder = new StringBuilder();
        void Row(IReadOnlyList<string> cells) =>
            builder.Append("| ").AppendJoin(" | ", Enumerable.Range(0, width).Select(i => i < cells.Count ? cells[i] : "")).Append(" |\n");
        // A Markdown table needs a header row: Notion's, or its first row.
        Row(rows[0]);
        builder.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", width))).Append('\n');
        foreach (var row in rows.Skip(1))
            Row(row);
        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>Rich text as Markdown: marks for annotations, links for http(s) and mailto destinations.</summary>
    public static string RichText(JsonElement richText)
    {
        if (richText.ValueKind != JsonValueKind.Array)
            return string.Empty;
        // Runs with the same marks and link are joined first, so marks never abut (**a****b**).
        var runs = new List<Run>();
        foreach (var item in richText.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var type = NotionApi.String(item, "type");
            string text;
            if (type == "equation")
                text = item.TryGetProperty("equation", out var eq) && NotionApi.String(eq, "expression") is { Length: > 0 } expression ? $"${expression}$" : "";
            else
                text = NotionApi.String(item, "plain_text") ?? (item.TryGetProperty("text", out var t) ? NotionApi.String(t, "content") : null) ?? "";
            if (text.Length == 0)
                continue;
            var annotations = item.TryGetProperty("annotations", out var a) ? a : default;
            var link = type == "equation" ? null
                : SafeUrl(item.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.Object && tx.TryGetProperty("link", out var l)
                    ? NotionApi.String(l, "url") : null)
                  ?? SafeUrl(NotionApi.String(item, "href"));
            var run = new Run(text, Bool(annotations, "bold"), Bool(annotations, "italic"), Bool(annotations, "strikethrough"),
                Bool(annotations, "code") && type != "equation", link);
            if (runs.Count > 0 && runs[^1].SameMarks(run))
                runs[^1] = runs[^1] with { Text = runs[^1].Text + run.Text };
            else
                runs.Add(run);
        }
        return string.Concat(runs.Select(r => r.Markdown()));
    }

    /// <summary>Rich text's plain text, as Notion gives it.</summary>
    public static string PlainText(JsonElement richText) =>
        richText.ValueKind != JsonValueKind.Array
            ? string.Empty
            : string.Concat(richText.EnumerateArray().Select(item => NotionApi.String(item, "plain_text") ?? ""));

    private sealed record Run(string Text, bool Bold, bool Italic, bool Strike, bool Code, string? Link)
    {
        public bool SameMarks(Run other) =>
            Bold == other.Bold && Italic == other.Italic && Strike == other.Strike && Code == other.Code && Link == other.Link;

        public string Markdown()
        {
            // Marks can't open or close on a space: keep the run's outer spaces outside them.
            var core = Text.Trim();
            if (core.Length == 0)
                return Text;
            var lead = Text[..Text.IndexOf(core, StringComparison.Ordinal)];
            var trail = Text[(lead.Length + core.Length)..];
            var inner = Code ? CodeSpan(core) : core;
            if (Strike)
                inner = $"~~{inner}~~";
            if (Italic)
                inner = $"*{inner}*";
            if (Bold)
                inner = $"**{inner}**";
            if (Link is not null)
                inner = $"[{(Code ? inner : EscapeLinkText(inner))}]({Destination(Link)})";
            return lead + inner + trail;
        }
    }

    /// <summary>A property value as one line of text (C37.3's row items), or empty. Never a person's email address.</summary>
    public static string PropertyValue(JsonElement property)
    {
        var type = NotionApi.String(property, "type");
        if (type is null || !property.TryGetProperty(type, out var value))
            return string.Empty;
        var text = Value(type, value);
        return Cell(text);
    }

    private static string Value(string type, JsonElement value)
    {
        switch (type)
        {
            case "title":
            case "rich_text":
                return PlainText(value);
            case "number":
                return value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
            case "select":
            case "status":
                return NotionApi.String(value, "name") ?? "";
            case "multi_select":
                return Join(value, v => NotionApi.String(v, "name"));
            case "date":
                return Date(value);
            case "people":
                return Join(value, Person);
            case "created_by":
            case "last_edited_by":
                return Person(value) ?? "";
            case "files":
                return Join(value, v => NotionApi.String(v, "name"));
            case "checkbox":
                return value.ValueKind == JsonValueKind.True ? "Yes" : value.ValueKind == JsonValueKind.False ? "No" : "";
            case "url":
            case "email":
            case "phone_number":
            case "created_time":
            case "last_edited_time":
                return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            case "formula":
                return NotionApi.String(value, "type") is { } formula && value.TryGetProperty(formula, out var result)
                    ? formula switch
                    {
                        "string" => result.ValueKind == JsonValueKind.String ? result.GetString() ?? "" : "",
                        "number" => result.ValueKind == JsonValueKind.Number ? result.GetRawText() : "",
                        "boolean" => result.ValueKind == JsonValueKind.True ? "Yes" : result.ValueKind == JsonValueKind.False ? "No" : "",
                        "date" => Date(result),
                        _ => ""
                    }
                    : "";
            case "relation":
                if (value.ValueKind != JsonValueKind.Array)
                    return "";
                var count = value.GetArrayLength();
                return count == 0 ? "" : count == 1 ? "1 page" : $"{count.ToString(CultureInfo.InvariantCulture)} pages";
            case "rollup":
                return NotionApi.String(value, "type") is { } rollup && value.TryGetProperty(rollup, out var rolled)
                    ? rollup switch
                    {
                        "number" => rolled.ValueKind == JsonValueKind.Number ? rolled.GetRawText() : "",
                        "date" => Date(rolled),
                        "array" => Join(rolled, v => NotionApi.String(v, "type") is { } t && v.TryGetProperty(t, out var inner) ? Value(t, inner) : null),
                        _ => ""
                    }
                    : "";
            case "unique_id":
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number)
                    return "";
                return NotionApi.String(value, "prefix") is { Length: > 0 } prefix ? $"{prefix}-{n.GetRawText()}" : n.GetRawText();
            case "verification":
                return NotionApi.String(value, "state") ?? "";
            case "place":
                return NotionApi.String(value, "name") ?? NotionApi.String(value, "address") ?? "";
            default:
                return "";
        }
    }

    /// <summary>A person's name, never their email address; null when they have none.</summary>
    private static string? Person(JsonElement user) =>
        NotionApi.String(user, "name") is { Length: > 0 } name && !name.Contains('@') ? name : null;

    private static string Date(JsonElement date)
    {
        var start = NotionApi.String(date, "start");
        var end = NotionApi.String(date, "end");
        return start is null ? "" : end is null ? start : $"{start} → {end}";
    }

    private static string Join(JsonElement array, Func<JsonElement, string?> select) =>
        array.ValueKind != JsonValueKind.Array
            ? ""
            : string.Join(", ", array.EnumerateArray().Select(select).Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>A table cell or a property value: one line, pipes escaped, at most <see cref="MaxCellChars"/>.</summary>
    public static string Cell(string? text)
    {
        var line = NotionApi.OneLine(text);
        if (line.Length > MaxCellChars)
            line = line[..MaxCellChars].TrimEnd() + "…";
        return line.Replace("|", "\\|", StringComparison.Ordinal);
    }

    private static JsonElement Rich(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("rich_text", out var rich) ? rich : default;

    private static string Indent(string text, string indent, string hanging)
    {
        if (indent.Length == 0 && hanging.Length == 0)
            return text;
        var lines = text.Split('\n');
        return string.Join('\n', lines.Select((line, i) => i == 0 ? indent + line : line.Length == 0 ? line : indent + hanging + line));
    }

    private static string Quote(string text) => string.Join('\n', text.Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));

    private static string Code(string code, string? language)
    {
        var fence = new string('`', Math.Max(3, LongestRun(code, '`') + 1));
        var info = language is null or "plain text" ? "" : new string(language.ToLowerInvariant().Replace(' ', '-')
            .Where(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '#' or '.' or '-').ToArray());
        return $"{fence}{info}\n{code.TrimEnd('\n')}\n{fence}";
    }

    private static string CodeSpan(string text)
    {
        var ticks = new string('`', LongestRun(text, '`') + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') ? " " : "";
        return $"{ticks}{pad}{text}{pad}{ticks}";
    }

    private static int LongestRun(string text, char c)
    {
        int longest = 0, current = 0;
        foreach (var ch in text)
        {
            current = ch == c ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }
        return longest;
    }

    /// <summary>The URL when it is http, https or mailto, else null.</summary>
    internal static string? SafeUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" ? url!.Trim() : null;

    private static string Destination(string url) =>
        url.Any(c => c is ' ' or '(' or ')' or '<' or '>') ? $"<{url.Replace("<", "%3C").Replace(">", "%3E")}>" : url;

    private static string EscapeLinkText(string text) => text.Replace("[", "\\[").Replace("]", "\\]");

    private static bool Bool(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static int? Int(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;
}
