using System.Text;
using DiffPlex;
using DiffPlex.Model;

namespace Arxtic.Application.Sources;

/// <summary>
/// A unified line diff (<c>diff -u</c> format, three lines of context) between two texts. When most lines differ,
/// or the diff would take too long to compute, it is <c>content replaced (N lines)</c> instead.
/// </summary>
public static class UnifiedDiff
{
    private const string TruncatedMarker = "... diff truncated ...\n";

    /// <summary>
    /// The most work a diff may take, in line comparisons. A line diff costs about (lines before + lines after) ×
    /// edits, so a long text gets fewer edits than a short one before it is summarized instead.
    /// </summary>
    public const long DefaultMaxWork = 50_000_000;

    /// <summary>Texts this short get a full diff even when every line changed.</summary>
    private const int SmallTextLines = 20;

    /// <summary>
    /// The diff from <paramref name="previous"/> to <paramref name="current"/>, at most about
    /// <paramref name="maxChars"/> characters (a cut diff ends with a marker line), or null when the texts have the
    /// same lines.
    /// </summary>
    public static string? Create(string previous, string current, int maxChars, long maxWork = DefaultMaxWork, int context = 3)
    {
        var before = previous.Split('\n');
        var after = current.Split('\n');
        if (before.AsSpan().SequenceEqual(after))
            return null;

        // Most lines differ: a full diff is long and slow to compute, and says no more than this.
        if (Math.Max(before.Length, after.Length) > SmallTextLines && SharedLines(before, after) * 2 < Math.Max(before.Length, after.Length))
            return Replaced(after.Length);

        // The diff library can't be stopped once it has started, so a diff with too many edits for its length is
        // summarized before it starts. Counting edits up to the cap costs at most the same work.
        var maxEdits = maxWork / (before.Length + after.Length);
        if (!EditsAtMost(before, after, maxEdits))
            return Replaced(after.Length);

        return Build(previous, current, maxChars, context);
    }

    private static string Replaced(int lines) => $"content replaced ({lines} {(lines == 1 ? "line" : "lines")})";

    /// <summary>How many lines of <paramref name="after"/> also occur in <paramref name="before"/> (counted as a multiset).</summary>
    private static int SharedLines(string[] before, string[] after)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in before)
            counts[line] = counts.GetValueOrDefault(line) + 1;

        var shared = 0;
        foreach (var line in after)
        {
            if (counts.TryGetValue(line, out var left) && left > 0)
            {
                counts[line] = left - 1;
                shared++;
            }
        }

        return shared;
    }

    /// <summary>
    /// Whether <paramref name="after"/> is at most <paramref name="maxEdits"/> line insertions and deletions away from
    /// <paramref name="before"/>: Myers' greedy forward search, stopped at the cap, after the common ends are skipped.
    /// </summary>
    internal static bool EditsAtMost(string[] before, string[] after, long maxEdits)
    {
        var start = 0;
        while (start < before.Length && start < after.Length && string.Equals(before[start], after[start], StringComparison.Ordinal))
            start++;
        var endA = before.Length;
        var endB = after.Length;
        while (endA > start && endB > start && string.Equals(before[endA - 1], after[endB - 1], StringComparison.Ordinal))
        {
            endA--;
            endB--;
        }

        var n = endA - start;
        var m = endB - start;
        if (maxEdits >= n + m)
            return true; // Deleting every line and inserting the new ones is never more edits than this.

        // Compare line numbers, not strings: each distinct line gets one.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var a = new int[n];
        var b = new int[m];
        for (var i = 0; i < n; i++)
            a[i] = Id(ids, before[start + i]);
        for (var i = 0; i < m; i++)
            b[i] = Id(ids, after[start + i]);

        var max = (int)maxEdits;
        var offset = max + 1;
        var furthest = new int[2 * max + 3]; // The furthest x reached on each diagonal k = x - y, at offset + k.
        for (var d = 0; d <= max; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && furthest[offset + k - 1] < furthest[offset + k + 1])
                    ? furthest[offset + k + 1]
                    : furthest[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[x] == b[y])
                {
                    x++;
                    y++;
                }

                furthest[offset + k] = x;
                if (x >= n && y >= m)
                    return true;
            }
        }

        return false;
    }

    private static int Id(Dictionary<string, int> ids, string line)
    {
        if (!ids.TryGetValue(line, out var id))
            ids[line] = id = ids.Count;
        return id;
    }

    private static string? Build(string previous, string current, int maxChars, int context)
    {
        var result = Differ.Instance.CreateLineDiffs(previous, current, false, false);
        var blocks = result.DiffBlocks;
        if (blocks.Count == 0)
            return null;

        var a = result.PiecesOld;
        var b = result.PiecesNew;
        var sb = new StringBuilder("--- previous\n+++ current\n");

        for (var i = 0; i < blocks.Count;)
        {
            // One hunk: this block and the next ones whose context would overlap it.
            var j = i;
            while (j + 1 < blocks.Count && blocks[j + 1].DeleteStartA - End(blocks[j]) <= 2 * context)
                j++;

            var first = blocks[i];
            var last = blocks[j];
            var aStart = Math.Max(0, first.DeleteStartA - context);
            var bStart = first.InsertStartB - (first.DeleteStartA - aStart);
            var aEnd = Math.Min(a.Count, End(last) + context);
            var bEnd = last.InsertStartB + last.InsertCountB + (aEnd - End(last));

            var hunk = new StringBuilder();
            hunk.Append("@@ -").Append(Range(aStart, aEnd - aStart)).Append(" +").Append(Range(bStart, bEnd - bStart)).Append(" @@\n");
            Lines(hunk, ' ', a, aStart, first.DeleteStartA);
            for (var k = i; k <= j; k++)
            {
                var block = blocks[k];
                Lines(hunk, '-', a, block.DeleteStartA, End(block));
                Lines(hunk, '+', b, block.InsertStartB, block.InsertStartB + block.InsertCountB);
                Lines(hunk, ' ', a, End(block), k < j ? blocks[k + 1].DeleteStartA : aEnd);
            }

            if (sb.Length + hunk.Length > maxChars)
            {
                var room = Math.Max(0, maxChars - sb.Length - TruncatedMarker.Length);
                var cut = hunk.ToString(0, Math.Min(room, hunk.Length));
                var lastLine = cut.LastIndexOf('\n');
                sb.Append(lastLine >= 0 ? cut[..(lastLine + 1)] : string.Empty).Append(TruncatedMarker);
                break;
            }

            sb.Append(hunk);
            i = j + 1;
        }

        return sb.ToString();
    }

    private static int End(DiffBlock block) => block.DeleteStartA + block.DeleteCountA;

    private static string Range(int start, int count) => count == 0 ? $"{start},0" : count == 1 ? $"{start + 1}" : $"{start + 1},{count}";

    private static void Lines(StringBuilder sb, char prefix, IReadOnlyList<string> lines, int from, int to)
    {
        for (var i = from; i < to; i++)
            sb.Append(prefix).Append(lines[i]).Append('\n');
    }
}
