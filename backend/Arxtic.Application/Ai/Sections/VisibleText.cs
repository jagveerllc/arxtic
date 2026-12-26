using System.Text;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// The text of patch Markdown that a reader is sure to see, for the share of the section a patch keeps (CONTRACTS C8,
/// <c>LargeDeletion</c>). It errs toward less: whatever may not show is left out, so more patches count as large
/// deletions, which is the safe direction. Left out: fenced code (all of it, Mermaid sources included), HTML comments,
/// reference definitions (in lists and quotes too), table cells past the delimiter row's columns, link and image
/// destinations and titles, image alt text and reference labels, autolinks and bare web or mail addresses, and
/// struck-through text. Character references are decoded only in the text left at the end, so they count as the
/// characters they stand for but never as Markdown syntax.
/// </summary>
internal static partial class VisibleText
{
    public static string Of(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return string.Empty;
        var text = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = WithoutFencedCode(text);
        text = HtmlComment().Replace(text, " ");
        text = WithoutReferenceDefinitions(text);
        text = WithoutExtraTableCells(text);
        text = WithoutLinkTargets(text);
        text = Autolink().Replace(text, " ");
        text = BareAddress().Replace(text, " ");
        text = TextNormalization.RemoveStrikethrough(text);
        text = SingleTildeStrike().Replace(text, " ");
        // Character references last: as in the document, a reference is a character and never makes structure (a
        // decoded `]`, `|` or line break doesn't end a label, split a cell or a line).
        return CharacterReferences.Decode(text);
    }

    /// <summary>
    /// Fenced code blocks, inside lists and quotes too: from an opening fence to the closing one, or to the end when
    /// it never closes.
    /// </summary>
    private static string WithoutFencedCode(string text)
    {
        var lines = text.Split('\n');
        var output = new StringBuilder(text.Length);
        string? fence = null;
        foreach (var line in lines)
        {
            if (fence is null)
            {
                var open = FenceOpen().Match(line);
                // A backtick fence's info string can't hold a backtick: "```a```" is a code span, not a fence.
                if (open.Success && !(open.Groups["fence"].Value[0] == '`' && open.Groups["info"].Value.Contains('`')))
                {
                    fence = open.Groups["fence"].Value;
                    continue;
                }
                output.Append(line).Append('\n');
            }
            else if (FenceClose().Match(line) is { Success: true } close &&
                     close.Groups["fence"].Value[0] == fence[0] && close.Groups["fence"].Length >= fence.Length)
            {
                fence = null;
            }
        }
        return output.ToString();
    }

    /// <summary>
    /// Link reference definitions (<c>[label]: destination "title"</c>), each with the lines after it up to a blank
    /// line, where a title may continue. A label may span lines (never a blank one), so each line is matched with the
    /// rest of its paragraph.
    /// </summary>
    private static string WithoutReferenceDefinitions(string text)
    {
        var lines = text.Split('\n');
        var output = new StringBuilder(text.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length > 0)
            {
                var end = i;
                while (end + 1 < lines.Length && lines[end + 1].Trim().Length > 0)
                    end++;
                if (ReferenceDefinition().IsMatch(string.Join('\n', lines[i..(end + 1)])))
                {
                    i = end;
                    continue;
                }
            }
            output.Append(lines[i]).Append('\n');
        }
        return output.ToString();
    }

    /// <summary>
    /// Table rows keep only as many cells as the delimiter row has columns: GFM drops the rest. A header row whose cell
    /// count differs from its delimiter row's isn't a table, so its lines stay as they are. A table ends at a blank
    /// line, a line without a pipe, or a line that starts another block: a list item, or another quote depth.
    /// </summary>
    private static string WithoutExtraTableCells(string text)
    {
        var lines = text.Split('\n');
        var output = new StringBuilder(text.Length);
        var columns = 0;
        var depth = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (columns > 0 && (line.Trim().Length == 0 || !line.Contains('|', StringComparison.Ordinal) ||
                                ListMarker().IsMatch(Row(line).Prefix) || Row(line).Prefix.Count(c => c == '>') != depth))
                columns = 0;
            if (columns == 0 && i + 1 < lines.Length && line.Contains('|', StringComparison.Ordinal) && DelimiterRow().Match(lines[i + 1]) is { Success: true } delimiter)
            {
                var count = Cells(delimiter.Groups["row"].Value).Count;
                if (Cells(Row(line).Row).Count == count)
                {
                    columns = count;
                    depth = Row(lines[i + 1]).Prefix.Count(c => c == '>');
                    output.Append(line).Append('\n').Append(lines[i + 1]).Append('\n');
                    i++;
                    continue;
                }
            }
            if (columns > 0)
            {
                var (prefix, row) = Row(line);
                line = prefix + "| " + string.Join(" | ", Cells(row).Take(columns)) + " |";
            }
            output.Append(line).Append('\n');
        }
        return output.ToString();
    }

    /// <summary>A table line's container prefix (quote and list markers, indentation) and its row.</summary>
    private static (string Prefix, string Row) Row(string line)
    {
        var prefix = ContainerPrefix().Match(line).Value;
        return (prefix, line[prefix.Length..]);
    }

    /// <summary>A row's cells: split on pipes that aren't escaped, without the outer pipes.</summary>
    private static List<string> Cells(string row)
    {
        var text = row.Trim();
        if (text.StartsWith('|'))
            text = text[1..];
        if (text.EndsWith('|') && !text.EndsWith("\\|", StringComparison.Ordinal))
            text = text[..^1];
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                cell.Append(text[i]).Append(text[++i]);
                continue;
            }
            if (text[i] == '|')
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
                continue;
            }
            cell.Append(text[i]);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    /// <summary>
    /// Inline links keep their text and lose <c>(destination "title")</c>; reference links lose their <c>[label]</c>;
    /// images lose everything, alt text included.
    /// </summary>
    private static string WithoutLinkTargets(string text)
    {
        var output = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                output.Append(c).Append(text[++i]);
                continue;
            }
            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[' && Closing(text, i + 1, '[', ']') is { } altEnd)
            {
                var end = altEnd;
                if (end + 1 < text.Length && text[end + 1] is '(' or '[' && Closing(text, end + 1, text[end + 1], text[end + 1] == '(' ? ')' : ']') is { } targetEnd)
                    end = targetEnd;
                output.Append(' ');
                i = end;
                continue;
            }
            if (c == ']' && i + 1 < text.Length && text[i + 1] is '(' or '[' &&
                Closing(text, i + 1, text[i + 1], text[i + 1] == '(' ? ')' : ']') is { } close)
            {
                output.Append("] ");
                i = close;
                continue;
            }
            output.Append(c);
        }
        return output.ToString();
    }

    /// <summary>
    /// Where the bracket or parenthesis opened at <paramref name="start"/> closes: nesting, backslash escapes, an angle
    /// bracket destination and quoted titles included; null when it doesn't close before a blank line.
    /// </summary>
    internal static int? Closing(string text, int start, char open, char close)
    {
        var depth = 0;
        char? quote = null;
        var angle = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n' && i + 1 < text.Length && text[i + 1] == '\n')
                return null;
            if (c == '\\')
            {
                i++;
                continue;
            }
            if (quote is { } q)
            {
                if (c == q)
                    quote = null;
                continue;
            }
            if (angle)
            {
                if (c == '>')
                    angle = false;
                continue;
            }
            if (open == '(' && depth == 1)
            {
                if (c == '<' && Previous(text, i, start) is '(')
                {
                    angle = true;
                    continue;
                }
                if (c is '"' or '\'' && i > start && char.IsWhiteSpace(text[i - 1]))
                {
                    quote = c;
                    continue;
                }
            }
            if (c == open)
                depth++;
            else if (c == close && --depth == 0)
                return i;
        }
        return null;
    }

    /// <summary>The character before <paramref name="at"/>, skipping whitespace, back to <paramref name="start"/>.</summary>
    private static char? Previous(string text, int at, int start)
    {
        for (var i = at - 1; i >= start; i--)
        {
            if (!char.IsWhiteSpace(text[i]))
                return text[i];
        }
        return null;
    }

    [GeneratedRegex(@"^[ \t>]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+)*(?<fence>(?>`{3,}|~{3,}))(?<info>.*)$")]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^[ \t>]*(?<fence>(?>`{3,}|~{3,}))[ \t]*$")]
    private static partial Regex FenceClose();

    [GeneratedRegex(@"<!--.*?(?:-->|\z)", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    /// <summary>
    /// A link reference definition, at the start of a line or after quote and list markers (a definition can start a
    /// list item or a quoted paragraph).
    /// </summary>
    [GeneratedRegex(@"^(?:[ \t]*(?:>|(?:[-*+]|\d{1,9}[.)])(?=[ \t]|$)))*[ \t]*\[(?:[^\]\\]|\\.)+\]:")]
    private static partial Regex ReferenceDefinition();

    /// <summary>A line's container prefix: indentation, quote markers and list markers.</summary>
    [GeneratedRegex(@"^(?:[ \t]*(?:>|(?:[-*+]|\d{1,9}[.)])(?=[ \t]|$)))*[ \t]*")]
    private static partial Regex ContainerPrefix();

    /// <summary>A list marker in a container prefix.</summary>
    [GeneratedRegex(@"(?:^|[ \t>])(?:[-*+]|\d{1,9}[.)])(?=[ \t]|$)")]
    private static partial Regex ListMarker();

    /// <summary>A GFM delimiter row (<c>|---|:--:|</c>), inside quotes and lists too.</summary>
    [GeneratedRegex(@"^(?:[ \t]*(?:>|(?:[-*+]|\d{1,9}[.)])(?=[ \t]|$)))*[ \t]*(?<row>\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?)[ \t]*$")]
    private static partial Regex DelimiterRow();

    [GeneratedRegex(@"<(?:[A-Za-z][A-Za-z0-9+.\-]{1,31}:[^\s<>]*|[^\s<>@]+@[^\s<>@]+)>")]
    private static partial Regex Autolink();

    [GeneratedRegex(@"(?:\b(?:https?|ftp|mailto):|\bwww\.)[^\s<>]*|[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex BareAddress();

    /// <summary>GFM's single-tilde strikethrough: <c>~text~</c>, opening before and closing after a non-space.</summary>
    [GeneratedRegex(@"(?<!~)~(?=[^\s~])[^~\n]*?(?<=[^\s~])~(?!~)")]
    private static partial Regex SingleTildeStrike();
}
