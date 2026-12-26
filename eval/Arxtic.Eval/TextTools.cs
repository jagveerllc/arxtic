using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;

namespace Arxtic.Eval;

/// <summary>
/// What the eval stands in for: the projection's block text and hash (the collab service computes them) and the
/// snapshot diff (the source checker computes it).
/// </summary>
public static partial class TextTools
{
    /// <summary>Plain text of a Markdown block, C2-normalized: syntax markers, table pipes and link targets removed.</summary>
    public static string PlainText(string markdown)
    {
        var text = TableRule().Replace(markdown, " ");
        text = Image().Replace(text, "$1");
        text = Link().Replace(text, "$1");
        text = LineMarker().Replace(text, "");
        text = Emphasis().Replace(text, "");
        text = text.Replace('|', ' ');
        return TextNormalization.Normalize(text);
    }

    /// <summary>Lowercase hex SHA-256 of <c>type\nnormalized markdown</c>, as <c>blockHash</c> in doc-core.</summary>
    public static string BlockHash(string type, string markdown) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{type}\n{TextNormalization.Normalize(markdown)}")));

    /// <summary>Lowercase words (letters and digits) of a text.</summary>
    public static List<string> Words(string text) =>
        Word().Matches(TextNormalization.Normalize(text)).Select(m => m.Value.ToLowerInvariant()).ToList();

    /// <summary>
    /// A unified line diff with three lines of context, or null when the texts are equal. Common leading and trailing
    /// lines are trimmed before a longest-common-subsequence pass, so long sources with a small change stay cheap.
    /// </summary>
    public static string? UnifiedDiff(string before, string after)
    {
        if (before == after)
            return null;
        var a = before.Split('\n');
        var b = after.Split('\n');

        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)])
            suffix++;

        var ops = new List<(char Kind, string Line, int A, int B)>();
        for (var i = 0; i < prefix; i++)
            ops.Add((' ', a[i], i, i));
        ops.AddRange(MiddleOps(a[prefix..(a.Length - suffix)], b[prefix..(b.Length - suffix)], prefix));
        for (var i = 0; i < suffix; i++)
            ops.Add((' ', a[a.Length - suffix + i], a.Length - suffix + i, b.Length - suffix + i));

        return Hunks(ops);
    }

    private static IEnumerable<(char, string, int, int)> MiddleOps(string[] a, string[] b, int offset)
    {
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                yield return (' ', a[x], offset + x, offset + y);
                x++; y++;
            }
            else if (x < a.Length && (y == b.Length || lcs[x + 1, y] >= lcs[x, y + 1]))
            {
                yield return ('-', a[x], offset + x, offset + y);
                x++;
            }
            else
            {
                yield return ('+', b[y], offset + x, offset + y);
                y++;
            }
        }
    }

    /// <summary>Changes closer than twice the context share a hunk.</summary>
    private static string Hunks(List<(char Kind, string Line, int A, int B)> ops)
    {
        const int context = 3;
        var changes = Enumerable.Range(0, ops.Count).Where(i => ops[i].Kind != ' ').ToList();
        var output = new StringBuilder();
        var g = 0;
        while (g < changes.Count)
        {
            var first = changes[g];
            var last = first;
            while (g + 1 < changes.Count && changes[g + 1] - last <= 2 * context)
                last = changes[++g];
            g++;

            var start = Math.Max(0, first - context);
            var hunk = ops.GetRange(start, Math.Min(ops.Count, last + context + 1) - start);
            output.Append($"@@ -{hunk[0].A + 1},{hunk.Count(o => o.Kind != '+')} +{hunk[0].B + 1},{hunk.Count(o => o.Kind != '-')} @@\n");
            foreach (var op in hunk)
                output.Append(op.Kind).Append(op.Line).Append('\n');
        }
        return output.ToString().TrimEnd('\n');
    }

    [GeneratedRegex(@"(?m)^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$")]
    private static partial Regex TableRule();

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"(?m)^\s*(?:#{1,6}\s+|>\s?|[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+)")]
    private static partial Regex LineMarker();

    [GeneratedRegex(@"\*\*|__|~~|`")]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
