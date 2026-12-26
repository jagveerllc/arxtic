using System.Globalization;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// One entry of a feed or a release list, as their connectors write it: <c>## title</c>, the line
/// <c>*yyyy-MM-dd HH:mm UTC*</c> right below it (with <c>, updated …</c> when it changed), its text, and a <c>Link:</c>
/// line. A quote of any part of it says which entry an edit writes about, so the edit may name the entry and give its
/// date without quoting those lines too (CONTRACTS C8, rule 8).
/// </summary>
internal sealed partial record DatedEntry(string Title, IReadOnlyList<DateTime> Dates, Prepared Text)
{
    public static IReadOnlyList<DatedEntry> In(string text)
    {
        var heads = Head().Matches(text);
        var entries = new List<DatedEntry>(heads.Count);
        for (var i = 0; i < heads.Count; i++)
        {
            var rest = text[heads[i].Index..(i + 1 < heads.Count ? heads[i + 1].Index : text.Length)];
            // A feed entry can have neither a date nor a link. GitHub release notes, unlike feeds,
            // can contain their own second-level headings inside a single release.
            if (!text.StartsWith("# Releases of ", StringComparison.Ordinal) && Heading().Match(rest, 1) is { Success: true } heading)
                rest = rest[..heading.Index];
            var link = Link().Match(rest);
            entries.Add(new DatedEntry(
                heads[i].Groups["title"].Value,
                heads[i].Groups["date"].Captures.Select(c => DateTime.TryParseExact(c.Value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateTime?)null)
                    .OfType<DateTime>().ToList(),
                Prepared.Of(link.Success ? rest[..(link.Index + link.Length)] : rest)));
        }
        return entries;
    }

    /// <summary>Whether <paramref name="markdown"/> has the title word for word. One without a letter could be any figure.</summary>
    public bool IsNamedIn(Prepared markdown)
    {
        var title = TextNormalization.NormalizeLoose(Title);
        return title.Any(char.IsLetter) && QuoteMatch.Contains(markdown.Loose, title);
    }

    [GeneratedRegex(@"^## (?<title>[^\r\n]+)\r?\n\*(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}) UTC(?:, updated (?<date>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}))?\*\r?$", RegexOptions.Multiline)]
    private static partial Regex Head();

    [GeneratedRegex(@"^Link: [^\r\n]+", RegexOptions.Multiline)]
    private static partial Regex Link();

    [GeneratedRegex(@"^## ", RegexOptions.Multiline)]
    private static partial Regex Heading();
}
