using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Domain.Documents;

namespace Arxtic.Application.Archives;

/// <summary>
/// An imported file's title and the content to convert (C48.2): the title from YAML front matter (<c>title:</c>), else
/// the first line when it is a level-1 heading, else the file name (without a Notion page id); front matter is
/// removed, and so is a first heading that repeats the title.
/// </summary>
public static partial class ArchiveTitles
{
    public static (string Title, string Content) FromMarkdown(string markdown, string path)
    {
        var (frontTitle, body) = WithoutFrontMatter(markdown);
        var (heading, rest) = FirstHeading(body);
        var title = Clean(frontTitle) ?? Clean(heading) ?? Clean(ArchivePaths.TitleFromFileName(path)) ?? "Untitled";
        if (heading is not null && string.Equals(Clean(heading), title, StringComparison.OrdinalIgnoreCase))
            body = rest;
        return (title, body);
    }

    /// <summary>The <c>&lt;title&gt;</c>, else the first <c>&lt;h1&gt;</c>, of the first 64 KiB (linear-time matching), else the file name.</summary>
    public static string FromHtml(string html, string path)
    {
        var head = html.Length > 64 * 1024 ? html[..(64 * 1024)] : html;
        var match = TitleTag().Match(head);
        if (!match.Success)
            match = HeadingTag().Match(head);
        var text = match.Success ? WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " ")) : null;
        return Clean(text) ?? Clean(ArchivePaths.TitleFromFileName(path)) ?? "Untitled";
    }

    /// <summary>Whitespace collapsed, control and format characters dropped, cut to a title's length; null when empty.</summary>
    public static string? Clean(string? title)
    {
        if (title is null)
            return null;
        var kept = new string(title.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray());
        var collapsed = Whitespace().Replace(kept, " ").Trim();
        if (collapsed.Length == 0)
            return null;
        return collapsed.Length <= Document.MaxTitleLength ? collapsed : collapsed[..Document.MaxTitleLength].TrimEnd();
    }

    /// <summary>The front matter's <c>title</c> (a plain, single- or double-quoted scalar), and the content after it.</summary>
    internal static (string? Title, string Body) WithoutFrontMatter(string markdown)
    {
        var text = markdown.StartsWith('﻿') ? markdown[1..] : markdown;
        if (!text.StartsWith("---\n", StringComparison.Ordinal) && !text.StartsWith("---\r\n", StringComparison.Ordinal))
            return (null, text);
        var lines = text.Split('\n');
        for (var i = 1; i < lines.Length && i < 500; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line is not ("---" or "..."))
                continue;
            string? title = null;
            foreach (var entry in lines[1..i])
            {
                var match = TitleLine().Match(entry.TrimEnd('\r'));
                if (match.Success)
                    title = Scalar(match.Groups[1].Value.Trim());
            }
            return (title, string.Join('\n', lines[(i + 1)..]));
        }
        return (null, text);
    }

    private static string? Scalar(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value);
            }
            catch (JsonException)
            {
                return value[1..^1];
            }
        }
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");
        return value;
    }

    /// <summary>The first non-blank line's text when it is an ATX level-1 heading, and the content without that line.</summary>
    private static (string? Heading, string Remainder) FirstHeading(string body)
    {
        var lines = body.Split('\n');
        var first = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (first < 0 || first > 50)
            return (null, body);
        var match = HeadingLine().Match(lines[first].TrimEnd('\r'));
        if (!match.Success)
            return (null, body);
        return (match.Groups[1].Value, string.Join('\n', lines[(first + 1)..]));
    }

    [GeneratedRegex(@"^title:\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"^ {0,3}#[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"<h1[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HeadingTag();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
