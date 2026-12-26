using System.Globalization;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// Character references in patch Markdown decoded as the document's Markdown parser (doc-core, through marked) decodes
/// them, so the checks see the characters a reader sees (CONTRACTS C8): decimal (1–7 digits) and hexadecimal (1–6)
/// references, and the named <c>&amp;amp;</c>, <c>&amp;lt;</c>, <c>&amp;gt;</c> and <c>&amp;quot;</c>, each ended by
/// <c>;</c>. A reference to no character (0, a surrogate, past U+10FFFF) is U+FFFD, and one to 0x80–0x9F is read
/// through HTML5's Windows-1252 table (<c>&amp;#150;</c> is an en dash, <c>&amp;#128;</c> the euro sign). Other named
/// references stay as they are, as the document shows them.
/// </summary>
internal static partial class CharacterReferences
{
    public static string Decode(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&', StringComparison.Ordinal))
            return text ?? string.Empty;
        return Reference().Replace(text, match =>
        {
            if (match.Groups["name"].Success)
            {
                return match.Groups["name"].Value switch
                {
                    "amp" => "&",
                    "lt" => "<",
                    "gt" => ">",
                    _ => "\""
                };
            }
            var hex = match.Groups["hex"].Success;
            var digits = hex ? match.Groups["hex"].Value : match.Groups["dec"].Value;
            var parsed = int.TryParse(digits, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out var code);
            if (!parsed || code is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
                return "\uFFFD";
            return code is >= 0x80 and <= 0x9F && Windows1252[code - 0x80] is var mapped and not '\0' ? mapped.ToString() : char.ConvertFromUtf32(code);
        });
    }

    /// <summary>HTML5's replacements for numeric references 0x80–0x9F; <c>\0</c> where it keeps the code point.</summary>
    private static readonly char[] Windows1252 =
    [
        '\u20AC', '\0', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\0', '\u017D', '\0',
        '\0', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\0', '\u017E', '\u0178'
    ];

    /// <summary>A reference, unless a backslash escapes its <c>&amp;</c> (an odd number of backslashes before it).</summary>
    [GeneratedRegex(@"(?<=(?:^|[^\\])(?:\\\\)*)&(?:#(?:[xX](?<hex>[0-9A-Fa-f]{1,6})|(?<dec>[0-9]{1,7}))|(?<name>amp|lt|gt|quot));")]
    private static partial Regex Reference();
}
