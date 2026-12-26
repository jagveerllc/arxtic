using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Sources;

/// <summary>
/// The text forms of source content. A snapshot stores <see cref="Clean"/> text, which keeps lines and indentation
/// for diffs and for the model; its content hash is the SHA-256 of the <see cref="NormalizeForHash"/> form
/// (CONTRACTS C2 text normalization), so whitespace, quote and dash variants don't count as changes.
/// </summary>
public static class SourceText
{
    /// <summary>
    /// Line endings become <c>\n</c>; invisible characters (zero-width spaces and joiners, byte order marks, soft
    /// hyphens, control characters other than tab) go; non-breaking spaces become spaces; trailing spaces go; runs of
    /// blank lines become one; and the whole text is trimmed.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var blankLines = 0;
        foreach (var rawLine in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = CleanLine(rawLine);
            if (line.Length == 0)
            {
                blankLines++;
                continue;
            }

            if (sb.Length > 0)
                sb.Append(blankLines > 0 ? "\n\n" : "\n");
            sb.Append(line);
            blankLines = 0;
        }

        return sb.ToString();
    }

    /// <summary>
    /// CONTRACTS C2 text normalization: Unicode NFKC; curly quotes to straight quotes; en and em dashes to
    /// <c>-</c>; non-breaking spaces to spaces; runs of whitespace (newlines too) to one space; trim.
    /// </summary>
    public static string NormalizeForHash(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        var pendingSpace = false;
        foreach (var c in normalized)
        {
            var mapped = c switch
            {
                '‘' or '’' or '‚' or '‛' => '\'',
                '“' or '”' or '„' or '‟' => '"',
                '–' or '—' => '-',
                ' ' or ' ' or ' ' => ' ',
                _ => c
            };

            if (char.IsWhiteSpace(mapped))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
                sb.Append(' ');
            pendingSpace = false;
            sb.Append(mapped);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Whether two web page texts differ only in what a reader doesn't count as a change (CONTRACTS C10): relative
    /// times ("19 days ago", "3h ago", "just now", "yesterday") and emphasis markers (<c>*</c> and <c>_</c> around
    /// words, as a word losing its italics). Compared in the <see cref="NormalizeForHash"/> form. Digits elsewhere
    /// still count, so a changed price or count is a change.
    /// </summary>
    public static bool SameExceptNoise(string? before, string? after)
    {
        try
        {
            return string.Equals(NormalizeForHash(StripNoise(before)), NormalizeForHash(StripNoise(after)), StringComparison.Ordinal);
        }
        catch (RegexMatchTimeoutException)
        {
            return false; // Too slow to tell: count it as a change, as before.
        }
    }

    /// <summary>The text with relative times replaced by one marker and emphasis markers removed.</summary>
    internal static string StripNoise(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var stripped = RelativeTime.Replace(text, "\u2063");
        return Emphasis.Replace(stripped, string.Empty);
    }

    private static readonly TimeSpan RegexBudget = TimeSpan.FromSeconds(2);

    // "19 days ago", "an hour ago", "a few minutes ago", "3h ago", "5 min. ago", "just now", "yesterday".
    private static readonly Regex RelativeTime = new(
        @"\b(?:(?:\d{1,4}|an?|one|a\s+few|few|several)\s*(?:s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?|w|wks?|weeks?|mos?|months?|y|yrs?|years?)\.?\s+ago|(?:just\s+now|a\s+moment\s+ago|moments\s+ago|yesterday))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget);

    // One to three '*' or '_' that open (no word character or marker before, a non-space after) or close (a
    // non-space before, no word character or marker after) emphasis. A list's "* " and a snake_case word stay.
    private static readonly Regex Emphasis = new(
        @"(?<![\w*_\\])[*_]{1,3}(?=[^\s*_])|(?<=[^\s*_\\])[*_]{1,3}(?![\w*_])",
        RegexOptions.CultureInvariant, RegexBudget);

    /// <summary>Lowercase hex SHA-256 of the UTF-8 <see cref="NormalizeForHash"/> form of <paramref name="text"/>.</summary>
    public static string Hash(string? text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeForHash(text))));

    private static string CleanLine(string line)
    {
        var sb = new StringBuilder(line.Length);
        foreach (var c in line)
        {
            switch (c)
            {
                case '​' or '‌' or '‍' or '⁠' or '﻿' or '­':
                    continue;
                case ' ' or ' ' or ' ':
                    sb.Append(' ');
                    continue;
                case '\t':
                    sb.Append(c);
                    continue;
            }

            if (!char.IsControl(c))
                sb.Append(c);
        }

        return sb.ToString().TrimEnd();
    }
}
