using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Arxtic.Infrastructure.Connectors.Jira;

/// <summary>
/// How the issue trackers' sources read (CONTRACTS C39): a Markdown table of the issues, an item per issue with its
/// facts and the start of its description, and a validator hashed over each issue's key and last update.
/// </summary>
public static class IssueText
{
    /// <summary>The most description an item keeps (C39: "the description's first 2,000 characters").</summary>
    public const int MaxDescriptionChars = 2000;

    /// <summary>The most one table cell shows.</summary>
    public const int MaxCellChars = 300;

    /// <summary>A Markdown table; every cell is cut to one line, with <c>|</c> escaped.</summary>
    public static string Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string?>> rows)
    {
        var text = new StringBuilder();
        text.Append("| ").AppendJoin(" | ", headers.Select(Cell)).Append(" |\n");
        text.Append('|').AppendJoin('|', headers.Select(_ => "---")).Append("|\n");
        foreach (var row in rows)
            text.Append("| ").AppendJoin(" | ", row.Select(Cell)).Append(" |\n");
        return text.ToString();
    }

    /// <summary>One line of text for a table cell, at most <see cref="MaxCellChars"/>.</summary>
    public static string Cell(string? value) => OneLine(value).Replace("|", "\\|", StringComparison.Ordinal);

    /// <summary><paramref name="value"/> on one line, at most <see cref="MaxCellChars"/>.</summary>
    public static string OneLine(string? value)
    {
        var line = string.Join(' ', (value ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        return line.Length <= MaxCellChars ? line : line[..MaxCellChars].TrimEnd() + "…";
    }

    /// <summary>An item's text: each fact on its own line, then the description's first <see cref="MaxDescriptionChars"/>.</summary>
    public static string Item(IEnumerable<(string Label, string? Value)> facts, string? description)
    {
        var text = new StringBuilder();
        foreach (var (label, value) in facts)
            if (!string.IsNullOrWhiteSpace(value))
                text.Append(label).Append(": ").Append(OneLine(value)).Append('\n');
        var body = description?.Trim();
        if (!string.IsNullOrEmpty(body))
            text.Append(text.Length > 0 ? "\n" : string.Empty).Append(body.Length <= MaxDescriptionChars ? body : body[..MaxDescriptionChars].TrimEnd());
        return text.ToString().TrimEnd();
    }

    /// <summary><c>&lt;prefix&gt;:&lt;hex SHA-256 of the lines, one per issue&gt;</c>.</summary>
    public static string Validator(string prefix, IEnumerable<string> lines) =>
        $"{prefix}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))}";

    /// <summary>A time as the table shows it: UTC, to the minute.</summary>
    public static string When(DateTimeOffset? time) =>
        time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>An absolute http or https URL, or null.</summary>
    public static string? WebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo) && url!.Length <= 2000
            ? uri.AbsoluteUri
            : null;

    /// <summary>
    /// An ISO 8601 time as the providers write them: Linear's <c>2026-01-05T10:00:00.000Z</c>, and Jira's
    /// <c>2026-01-05T10:00:00.000+0000</c>, whose offset has no colon.
    /// </summary>
    public static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        // +0000 → +00:00, which DateTimeOffset reads.
        if (value.Length > 5 && (value[^5] == '+' || value[^5] == '-') && value[^4..].All(char.IsAsciiDigit) && value.IndexOf('T') > 0)
            value = $"{value[..^2]}:{value[^2..]}";
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    }
}
