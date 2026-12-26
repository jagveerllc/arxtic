using System.Globalization;
using System.Text;
using Arxtic.Application.Ai.Sections;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Application.Pipeline.Runs;

/// <summary>
/// The built-in Add new items format (CONTRACTS C14), used when the section has no instruction: one list item per entry,
/// <c>[title](url), date</c>, without a model call. Titles come from feeds and releases, so Markdown in them is
/// escaped and only http(s) links are kept.
/// </summary>
public static class BuiltInEntries
{
    /// <summary>The entries as a bulleted list: newest first for <see cref="AddPosition.Top"/>, oldest first otherwise.</summary>
    public static string Markdown(IReadOnlyList<LiveSectionItem> items, AddPosition position)
    {
        var ordered = position == AddPosition.Top
            ? items.OrderByDescending(When).ThenBy(i => i.ItemKey, StringComparer.Ordinal)
            : items.OrderBy(When).ThenBy(i => i.ItemKey, StringComparer.Ordinal);
        return string.Join("\n", ordered.Select(Line));
    }

    public static string Line(LiveSectionItem item)
    {
        var title = Escape(string.IsNullOrWhiteSpace(item.Title) ? item.ItemKey : item.Title);
        var line = new StringBuilder("- ");
        if (SafeUrl(item.Url) is { } url)
            line.Append('[').Append(title).Append("](").Append(url).Append(')');
        else
            line.Append(title);
        if (item.PublishedAt is { } published)
            line.Append(", ").Append(published.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return line.ToString();
    }

    /// <summary>
    /// Whether the section only holds its placeholder (a leading heading may stand above it), so the first fill replaces
    /// it (C8: an exact placeholder paragraph or an empty one).
    /// </summary>
    public static bool IsPlaceholder(IReadOnlyList<SectionBlock> blocks, string? title) => SectionLayout.OnlyPlaceholder(blocks, title);

    /// <summary>When an entry was published, else when Arxtic first saw it.</summary>
    internal static DateTimeOffset When(LiveSectionItem item) => item.PublishedAt ?? new DateTimeOffset(DateTime.SpecifyKind(item.FirstSeenAt, DateTimeKind.Utc));

    private static string? SafeUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)
            : null;

    /// <summary>Backslash-escapes the characters Markdown would read as formatting, and keeps it on one line.</summary>
    internal static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var c in text.ReplaceLineEndings(" ").Trim())
        {
            if (@"\`*_[]()<>~=|".Contains(c))
                escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }
}
