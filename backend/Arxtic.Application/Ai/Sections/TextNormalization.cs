using System.Text;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// The text normalization of CONTRACTS C2, as <c>@arxtic/doc-core</c>'s <c>normalizeText</c> does it: Unicode NFKC,
/// curly quotes to straight, en and em dashes to <c>-</c>, non-breaking spaces to spaces, whitespace runs collapsed,
/// trimmed. "Whitespace" is the contract's exact class (<see cref="WhitespaceClass"/>), never <c>\s</c>: .NET's
/// <c>\s</c> matches U+0085 but not U+FEFF, and JavaScript's the reverse.
/// </summary>
public static partial class TextNormalization
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var builder = new StringBuilder(text.Normalize(NormalizationForm.FormKC));
        builder
            .Replace('‘', '\'').Replace('’', '\'').Replace('‚', '\'').Replace('‛', '\'')
            .Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"')
            .Replace('–', '-').Replace('—', '-')
            .Replace(' ', ' ');
        return Whitespace().Replace(builder.ToString(), " ").Trim(' ');
    }

    /// <summary>
    /// <see cref="Normalize"/>, then struck-through spans (<c>~~…~~</c>) are removed, Markdown punctuation (table
    /// pipes, emphasis, heading and quote markers, code ticks, backslash escapes) becomes space, whitespace collapses
    /// again, and case is folded. Used as a second, looser citation match, so a quote copied without a table's pipes
    /// still verifies. <c>~</c> is never ignored, so struck-through text can't be quoted as if it were current
    /// (CONTRACTS C8, citation rule 4), and a <c>&gt;</c> next to a number is kept: <c>&gt;20 seats</c> isn't
    /// <c>20 seats</c>.
    /// </summary>
    public static string NormalizeLoose(string? text)
    {
        var normalized = Strikethrough().Replace(Normalize(text), " ");
        return Whitespace().Replace(MarkdownPunctuation().Replace(normalized, " "), " ").Trim(' ').ToLowerInvariant();
    }

    /// <summary>The text with struck-through spans (<c>~~…~~</c>) removed.</summary>
    public static string RemoveStrikethrough(string text) => Strikethrough().Replace(text, " ");

    /// <summary>CONTRACTS C2 whitespace, the same characters in TypeScript and .NET.</summary>
    public const string WhitespaceClass = @"[\t\n\v\f\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]";

    [GeneratedRegex(WhitespaceClass + "+")]
    private static partial Regex Whitespace();

    /// <summary>Markdown punctuation; a <c>&gt;</c> after a digit or before a number (a digit, sign or currency) isn't.</summary>
    [GeneratedRegex(@"[|*_`#\\]+|(?<!\d)>(?![\d\p{Sc}\p{Pd}\u2212\u02D7\u2500\u2043\u2796\u30FC\u1428\u2CBA\u4E00])")]
    private static partial Regex MarkdownPunctuation();

    [GeneratedRegex(@"~~.*?~~", RegexOptions.Singleline)]
    private static partial Regex Strikethrough();
}
