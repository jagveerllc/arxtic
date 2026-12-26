using System.Globalization;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// Finds a fragment in a text only where it starts and ends on a boundary (CONTRACTS C8, citation rule 1): a match
/// may not begin or end inside a word or a number. <c>5/mo</c> isn't found in <c>$15/mo</c>, <c>Team: $4</c> isn't
/// found in <c>Team: $49</c>, <c>$49</c> isn't found in <c>$49.50</c>, <c>5% this year</c> isn't found in
/// <c>-5% this year</c> or <c>20 seats</c> in <c>&gt;20 seats</c> (a minus-like dash or a comparator right before a
/// number belongs to it, unless it follows a letter or digit, as a hyphen in a date or <c>COVID-19</c>, or the end of a
/// tag in <c>&lt;u&gt;20</c>), and <c>Enterprise: 1</c> isn't found in
/// <c>Enterprise: 1 500</c> or <c>1'500</c> (a digit group). Both strings should already be C2-normalized the same
/// way, which turns non-breaking spaces, including U+202F, into spaces.
/// </summary>
public static class QuoteMatch
{
    public static bool Contains(string text, string fragment)
    {
        if (fragment.Length == 0)
            return false;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(fragment, at + 1, StringComparison.Ordinal))
        {
            if (StartsOnBoundary(text, at, fragment) && EndsOnBoundary(text, at + fragment.Length, fragment))
                return true;
        }
        return false;
    }

    private static bool StartsOnBoundary(string text, int start, string fragment)
    {
        if (start == 0)
            return true;
        var first = fragment[0];
        var before = text[start - 1];
        if (IsWordChar(first) && IsWordChar(before))
            return false;
        // A sign or comparator: "5%" out of "-5%", "$5" out of "-$5", "20" out of ">20". After a letter or digit it is a
        // hyphen or the end of a tag instead ("2026-10-28", "COVID-19", "<u>20").
        if ((IsMinus(before) || IsComparator(before)) && StartsNumber(fragment, 0) && !(start >= 2 && char.IsLetterOrDigit(text[start - 2])))
            return false;
        if (char.IsDigit(first))
        {
            // "50" out of "49.50".
            if (before is '.' or ',' && start >= 2 && char.IsDigit(text[start - 2]))
                return false;
            // "500" out of "1 500" or "1'500".
            if (IsGroupSeparator(before) && start >= 2 && char.IsDigit(text[start - 2]) && IsDigitGroup(fragment, 0))
                return false;
        }
        // ".50" out of "49.50".
        return !(first is '.' or ',' && fragment.Length > 1 && char.IsDigit(fragment[1]) && char.IsDigit(before));
    }

    private static bool EndsOnBoundary(string text, int end, string fragment)
    {
        if (end == text.Length)
            return true;
        var last = fragment[^1];
        var after = text[end];
        if (IsWordChar(last) && IsWordChar(after))
            return false;
        if (char.IsDigit(last))
        {
            // "$49" out of "$49.50".
            if (after is '.' or ',' && end + 1 < text.Length && char.IsDigit(text[end + 1]))
                return false;
            // "1" out of "1 500" or "1'500".
            if (IsGroupSeparator(after) && IsDigitGroup(text, end + 1))
                return false;
        }
        // "growth: -" out of "growth: -5%", "Teams: >" out of "Teams: >20" (a sign or comparator, as in NumberPattern:
        // not after a letter or digit).
        if ((IsMinus(last) || IsComparator(last)) && StartsNumber(text, end) && !(end >= 2 && char.IsLetterOrDigit(text[end - 2])))
            return false;
        // "$49." out of "$49.50".
        return !(last is '.' or ',' && fragment.Length > 1 && char.IsDigit(fragment[^2]) && char.IsDigit(after));
    }

    /// <summary>Exactly three digits at <paramref name="at"/>, not followed by another digit.</summary>
    internal static bool IsDigitGroup(string text, int at) =>
        at + 3 <= text.Length && char.IsDigit(text[at]) && char.IsDigit(text[at + 1]) && char.IsDigit(text[at + 2]) &&
        (at + 3 == text.Length || !char.IsDigit(text[at + 3]));

    private static bool IsGroupSeparator(char c) => c is ' ' or '\'' or ' ' or ' ';

    /// <summary>
    /// A minus-like dash (<see cref="Figures.MinusClass"/>): any dash (Unicode Pd), the minus sign and its
    /// look-alikes, letters that look like one included.
    /// </summary>
    internal static bool IsMinus(char c) =>
        char.GetUnicodeCategory(c) == UnicodeCategory.DashPunctuation ||
        c is '\u2212' or '\u02D7' or '\u2500' or '\u2043' or '\u2796' or '\u30FC' or '\u1428' or '\u2CBA' or '\u4E00';

    /// <summary>A comparator that belongs to the figure after it (<see cref="Figures.ComparatorClass"/>).</summary>
    internal static bool IsComparator(char c) => c is '<' or '>' or '\u2264' or '\u2265' or '\u2A7D' or '\u2A7E';

    /// <summary>A number starts at <paramref name="at"/>: a digit, or a currency symbol or sign right before one.</summary>
    private static bool StartsNumber(string text, int at)
    {
        if (at >= text.Length)
            return false;
        if (char.IsDigit(text[at]))
            return true;
        if (!(IsCurrency(text[at]) || IsMinus(text[at])))
            return false;
        var next = at + 1 < text.Length && text[at + 1] == ' ' ? at + 2 : at + 1;
        return next < text.Length && (char.IsDigit(text[next]) || (IsCurrency(text[next]) && next + 1 < text.Length && char.IsDigit(text[next + 1])));
    }

    private static bool IsCurrency(char c) => c is '$' or '\u20ac' or '\u00a3' or '\u00a5' or '\u20b9';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c);
}
