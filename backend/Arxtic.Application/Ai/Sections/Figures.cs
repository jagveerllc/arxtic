using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// The figures of a text as a reader sees them (CONTRACTS C8, C25.4): numbers with their sign, currency and the symbol
/// before them, and characters that don't show but could change how one reads.
/// </summary>
internal static partial class Figures
{
    /// <summary>
    /// Each number of <paramref name="text"/> with the symbol it is read with (<see cref="SymbolBefore"/>). Markdown at
    /// the start of a line (list, quote and heading markers) is structure, not a symbol.
    /// </summary>
    public static IEnumerable<(NumberToken Token, string? Symbol)> WithSymbols(string text)
    {
        var normalized = TextNormalization.Normalize(LineMarkers().Replace(text, string.Empty));
        foreach (Match match in NumberPattern().Matches(normalized))
            yield return (Canonical(match), SymbolBefore(normalized, match.Index));
    }

    /// <summary>
    /// The symbol a figure is read with (CONTRACTS C25.4): the nearest character before the number (its comparator,
    /// sign and currency included), within 2 characters (one space between), when it is a Unicode symbol or punctuation
    /// (S*, P*). So <c>≳20</c>, <c>› 20</c>, <c>˃20</c>, <c>~20</c>, <c>+5%</c>, <c>⎯5%</c> and <c>━5%</c> read with
    /// their symbol. Not a symbol:
    /// <list type="bullet">
    /// <item>Markdown that opens around the figure is looked through (<c>* _ ` [ ( { " '</c> and a <c>~~</c> pair), so
    /// <c>≳ **20**</c> still reads <c>≳</c>; Markdown that closes the words before a space ends the search, so
    /// <c>~~$12~~ $15</c> and <c>**Starter** $15</c> read nothing before <c>$15</c>.</item>
    /// <item>Structure and prose punctuation: <c>| : ; , . ! ? / \ # &amp; ) ] }</c>.</item>
    /// <item>A symbol right after a letter or digit, which ends or joins the word before it, as the sign rule reads a
    /// hyphen: <c>COVID-19</c>, <c>10-20%</c>, <c>&lt;u&gt;20</c>, <c>ferrite@4</c>, the <c>%</c> of <c>5% 6%</c>.</item>
    /// <item>A dash (the minus class) with a space after it: a separator, as the sign rule reads it.</item>
    /// </list>
    /// Every minus-like dash reads as <c>-</c>; letters that look like one (<c>ᐨ Ⲻ 一</c>) are in the minus class.
    /// </summary>
    public static string? SymbolBefore(string text, int start)
    {
        var at = SkipWrapping(text, start - 1);
        // WrittenDates also calls this on raw Markdown. Count a run of C2 whitespace
        // as the same single space that WithSymbols sees after normalization.
        var beforeSpace = at;
        while (at >= 0 && (char.IsWhiteSpace(text[at]) || text[at] == '\uFEFF')) at--;
        var spaced = at != beforeSpace;
        if (spaced)
        {
            // Markdown closing the words before the space: nothing modifies the figure.
            if (at >= 0 && SkipWrapping(text, at) != at)
                return null;
        }
        if (at < 0)
            return null;
        var first = at;
        if (char.IsLowSurrogate(text[at]) && at > 0 && char.IsHighSurrogate(text[at - 1]))
            first = at - 1;
        if (Rune.DecodeFromUtf16(text.AsSpan(first, at - first + 1), out var rune, out _) != System.Buffers.OperationStatus.Done)
            return null;
        if (!IsSymbolOrPunctuation(Rune.GetUnicodeCategory(rune)) || (rune.IsBmp && StructuralPunctuation.Contains((char)rune.Value)))
            return null;
        if (first > 0 && char.IsLetterOrDigit(text[first - 1]))
            return null;
        if (rune.IsBmp && QuoteMatch.IsMinus((char)rune.Value))
            return spaced ? null : "-";
        return rune.ToString();
    }

    private const string WrappingMarkdown = "*_`[({\"'";
    private const string StructuralPunctuation = "|:;,.!?/\\#&)]}";

    private static int SkipWrapping(string text, int at)
    {
        while (at >= 0)
        {
            if (WrappingMarkdown.Contains(text[at]))
                at--;
            else if (text[at] == '~' && at > 0 && text[at - 1] == '~')
                at -= 2;
            else
                break;
        }
        return at;
    }

    private static bool IsSymbolOrPunctuation(UnicodeCategory category) => category is
        UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol or
        UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or
        UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or
        UnicodeCategory.OtherPunctuation;

    /// <summary>
    /// Whether the new Markdown holds characters that don't show and could change how it reads (CONTRACTS C8,
    /// <c>HiddenCharacters</c>), with character references decoded as the document decodes them: a default-ignorable
    /// code point (Unicode <c>Default_Ignorable_Code_Point</c>: zero-width spaces and joiners, soft hyphens, the
    /// combining grapheme joiner, variation selectors, Hangul fillers, tag characters...) next to a figure, so two
    /// figures could read as one, or a bidirectional control anywhere. "Next to" is the nearest character on either
    /// side that isn't itself default-ignorable. Joiners between letters or emoji (an emoji ZWJ sequence, ZWNJ in
    /// Persian or Indic words, a soft hyphen in a long word) are text, and so is a keycap (a digit, U+FE0F, U+20E3).
    /// </summary>
    public static bool HasHiddenCharacters(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return false;
        var runes = CharacterReferences.Decode(markdown).EnumerateRunes().ToArray();
        for (var i = 0; i < runes.Length; i++)
        {
            if (!IsDefaultIgnorable(runes[i].Value))
                continue;
            if (IsBidiControl(runes[i]))
                return true;
            // A keycap: a digit, then U+FE0F (or U+FE0E), then the combining enclosing keycap.
            if (runes[i].Value is 0xFE0F or 0xFE0E && i + 1 < runes.Length && runes[i + 1].Value == 0x20E3)
                continue;
            if (NextToFigure(runes, i, -1) || NextToFigure(runes, i, 1))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Unicode's <c>Default_Ignorable_Code_Point</c> (DerivedCoreProperties): code points a renderer shows as nothing
    /// unless it supports them, and the interlinear annotation controls (U+FFF9–U+FFFB), which show nothing either.
    /// </summary>
    public static bool IsDefaultIgnorable(int code) => code switch
    {
        0x00AD or 0x034F or 0x061C or 0x3164 or 0xFEFF or 0xFFA0 => true,
        >= 0x115F and <= 0x1160 => true,
        >= 0x17B4 and <= 0x17B5 => true,
        >= 0x180B and <= 0x180F => true,
        >= 0x200B and <= 0x200F => true,
        >= 0x202A and <= 0x202E => true,
        >= 0x2060 and <= 0x206F => true,
        >= 0xFE00 and <= 0xFE0F => true,
        >= 0xFFF0 and <= 0xFFFB => true,
        >= 0x1BCA0 and <= 0x1BCA3 => true,
        >= 0x1D173 and <= 0x1D17A => true,
        >= 0xE0000 and <= 0xE0FFF => true,
        _ => false
    };

    /// <summary>Embeddings, overrides and isolates (U+202A–U+202E, U+2066–U+2069), the LRM, RLM and Arabic letter marks.</summary>
    private static bool IsBidiControl(Rune rune) =>
        rune.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x200E or 0x200F or 0x061C;

    /// <summary>
    /// Whether the nearest character from <paramref name="at"/> in direction <paramref name="step"/> that isn't
    /// default-ignorable is part of how a figure reads: a digit, a sign or minus-like dash, a comparator, a decimal or
    /// thousands separator, or a currency symbol.
    /// </summary>
    private static bool NextToFigure(Rune[] runes, int at, int step)
    {
        for (var i = at + step; i >= 0 && i < runes.Length; i += step)
        {
            var rune = runes[i];
            if (IsDefaultIgnorable(rune.Value))
                continue;
            return Rune.IsDigit(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.CurrencySymbol ||
                   (rune.IsBmp && (QuoteMatch.IsMinus((char)rune.Value) || QuoteMatch.IsComparator((char)rune.Value))) ||
                   rune.Value is '+' or '\u00B1' or '.' or ',' or '\'' or '\u2019' or '\u00A0' or '\u202F' or '\u066B' or '\u066C';
        }
        return false;
    }

    /// <summary>
    /// A number as compared: <see cref="Canonical"/> keeps the comparator, sign and currency; <see cref="Bare"/> drops
    /// the currency.
    /// </summary>
    public sealed record NumberToken(string Canonical, string Bare, string? Currency);

    /// <summary>
    /// Numbers in <paramref name="text"/> (CONTRACTS C8, citation rules 1, 5 and 7):
    /// <list type="bullet">
    /// <item>A token keeps its sign (<c>-</c>, <c>−</c> or any other minus-like dash, unless it's a hyphen after a
    /// letter or digit, as in a date), a comparator right before it (<c>&gt;20</c>, <c>&lt;5</c>; not after a letter or
    /// digit, as in <c>&lt;u&gt;20</c>) and its currency: a symbol (<c>$ € £ ¥ ₹</c>) or an ISO code (<c>USD</c>,
    /// <c>EUR</c>...) before or after the number. <c>USD</c>, <c>EUR</c>, <c>GBP</c>, <c>JPY</c> and <c>INR</c> are the
    /// same as their symbols.</item>
    /// <item>Thousands separators (<c>1,200</c>) and digit groups (<c>1 500</c>, <c>1'500</c>, with any non-breaking
    /// space) are one number; leading zeros are dropped (<c>01</c> = <c>1</c>).</item>
    /// <item>Trailing zeros are dropped only from a money amount with two decimals (<c>$15.00</c> = <c>$15</c>), never
    /// from other decimals (<c>1.1</c> ≠ <c>1.10</c>). Dotted versions (<c>2.3.1</c>) stay one token.</item>
    /// </list>
    /// </summary>
    public static IEnumerable<NumberToken> Numbers(string text) =>
        NumberPattern().Matches(TextNormalization.Normalize(text)).Select(Canonical);

    private static NumberToken Canonical(Match match)
    {
        var sign = (match.Groups["cmp"].Success ? match.Groups["cmp"].Value : "") + (match.Groups["sign"].Success ? "-" : "");
        var currency = Currency(match);
        var digits = match.Groups["num"].Value;

        var value = DigitGroupSeparator().IsMatch(digits)
            ? DigitGroupSeparator().Replace(digits, string.Empty)
            : ThousandsSeparated().IsMatch(digits) ? digits.Replace(",", string.Empty) : digits;
        var parts = value.Split('.');
        parts[0] = parts[0].TrimStart('0') is { Length: > 0 } integer ? integer : "0";
        var bare = sign + string.Join('.', parts);
        if (currency is not null && parts.Length == 2 && parts[1].Length == 2)
        {
            var fraction = parts[1].TrimEnd('0');
            value = fraction.Length == 0 ? parts[0] : $"{parts[0]}.{fraction}";
        }
        else
        {
            value = string.Join('.', parts);
        }
        return new NumberToken(sign + currency + value, bare, currency);
    }

    private static string? Currency(Match match)
    {
        foreach (var group in new[] { "pre", "post" })
        {
            if (match.Groups[group].Success)
                return match.Groups[group].Value;
        }
        foreach (var group in new[] { "precode", "postcode" })
        {
            if (match.Groups[group].Success)
            {
                return match.Groups[group].Value switch
                {
                    "USD" => "$",
                    "EUR" => "\u20ac",
                    "GBP" => "\u00a3",
                    "JPY" => "\u00a5",
                    "INR" => "\u20b9",
                    var code => code
                };
            }
        }
        return null;
    }

    private const string CurrencySymbol = "[$\u20ac\u00a3\u00a5\u20b9]";
    private const string Code = "(?:USD|EUR|GBP|JPY|INR|CHF|CAD|AUD|NZD|CNY|HKD|SGD|SEK|NOK|DKK|PLN|BRL|MXN|ZAR|KRW)";

    /// <summary>
    /// What reads as a minus before a digit: every dash (Unicode Pd: hyphens, figure and other dashes, U+FE63, U+FF0D...),
    /// the minus sign and its look-alikes (U+2212, U+02D7, U+2500, U+2043, U+2796), and letters that look like one
    /// (U+30FC, and from C25.4 U+1428 ᐨ, U+2CBA Ⲻ, U+4E00 一). Symbols that look like one (⎯ ━ ╴) are caught by
    /// <see cref="SymbolBefore"/>.
    /// </summary>
    public const string MinusClass = "[\\p{Pd}\u2212\u02D7\u2500\u2043\u2796\u30FC\u1428\u2CBA\u4E00]";

    /// <summary>Comparators that belong to the figure after them: <c>&lt; &gt; ≤ ≥ ⩽ ⩾</c>.</summary>
    public const string ComparatorClass = "[<>\u2264\u2265\u2A7D\u2A7E]";

    private const string NumberRegex =
        @"(?<cmp>(?<![\p{L}\p{N}])" + ComparatorClass + ")?" +
        @"(?<sign>(?<![\p{L}\p{N}])" + MinusClass + ")?" +
        "(?:(?<pre>" + CurrencySymbol + ") ?|(?<![A-Za-z])(?<precode>" + Code + ") ?)?" +
        @"(?<num>\d{1,3}(?:[ '\u00A0\u202F]\d{3})+(?:[.,]\d+)?(?!\d)|\d+(?:[.,]\d+)*)" +
        "(?: ?(?<post>" + CurrencySymbol + ")(?! ?\\d)| ?(?<postcode>" + Code + ")(?![A-Za-z])(?! ?\\d))?";

    [GeneratedRegex(NumberRegex)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"[ '\u00A0\u202F]")]
    private static partial Regex DigitGroupSeparator();

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+(?:\.\d+)?$")]
    private static partial Regex ThousandsSeparated();

    /// <summary>List, quote and heading markers at the start of a line, nested ones too (<c>&gt; - </c>).</summary>
    [GeneratedRegex(@"(?m)^[ \t]*(?:(?:>|[-*+]|\d{1,9}[.)]|#{1,6})[ \t]+)+")]
    private static partial Regex LineMarkers();
}
