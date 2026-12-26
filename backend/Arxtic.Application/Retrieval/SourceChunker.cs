namespace Arxtic.Application.Retrieval;

/// <summary>A chunk of a text: its place and span, its exact text, and what is embedded for it (the text trimmed).</summary>
public sealed record TextChunk(int Index, int Start, int Length, string Text)
{
    public string Input => Text.Trim();

    public int TokenEstimate => (Length + SourceChunker.CharsPerToken - 1) / SourceChunker.CharsPerToken;
}

/// <summary>
/// Splits a snapshot's text into chunks of about <c>Retrieval:ChunkTokens</c> (C43.3): whole paragraphs while they fit,
/// split at blank lines; a paragraph longer than a chunk at its lines; never inside a line, except a line longer than
/// four chunks (minified JSON, say), which is split at a space. The chunks tile the text exactly, line breaks
/// included, so adjacent chunks joined are verbatim text. A chunk that would hold only whitespace joins its neighbour.
/// </summary>
public static class SourceChunker
{
    public const int CharsPerToken = 4;

    /// <summary>A line longer than this many chunks is split at a space.</summary>
    public const int MaxLineChunks = 4;

    public static IReadOnlyList<TextChunk> Split(string text, int chunkTokens)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var target = Math.Max(1, chunkTokens) * CharsPerToken;

        var spans = new List<(int Start, int Length)>();
        int start = -1, length = 0;
        foreach (var unit in Units(text, target))
        {
            if (start >= 0 && length + unit.Length > target)
            {
                spans.Add((start, length));
                start = -1;
            }
            if (start < 0)
            {
                start = unit.Start;
                length = 0;
            }
            length += unit.Length;
        }
        if (start >= 0)
            spans.Add((start, length));

        // Whitespace-only spans (blank lines before the first paragraph, say) join a neighbour.
        var merged = new List<(int Start, int Length)>();
        foreach (var span in spans)
        {
            var blank = text.AsSpan(span.Start, span.Length).IsWhiteSpace();
            if (blank && merged.Count > 0)
                merged[^1] = (merged[^1].Start, merged[^1].Length + span.Length);
            else if (merged.Count > 0 && text.AsSpan(merged[^1].Start, merged[^1].Length).IsWhiteSpace())
                merged[^1] = (merged[^1].Start, merged[^1].Length + span.Length);
            else
                merged.Add(span);
        }
        return merged.Select((s, i) => new TextChunk(i, s.Start, s.Length, text.Substring(s.Start, s.Length))).ToList();
    }

    /// <summary>
    /// What chunks are packed from, in order, covering the text: each paragraph (its lines and the blank lines after it)
    /// that fits a chunk; the lines of one that doesn't; the pieces of a line longer than <see cref="MaxLineChunks"/>.
    /// </summary>
    private static IEnumerable<(int Start, int Length)> Units(string text, int target)
    {
        foreach (var paragraph in Paragraphs(text))
        {
            if (paragraph.Length <= target)
            {
                yield return paragraph;
                continue;
            }
            foreach (var line in Lines(text, paragraph.Start, paragraph.Start + paragraph.Length))
            {
                if (line.Length <= target * MaxLineChunks)
                {
                    yield return line;
                    continue;
                }
                foreach (var piece in Pieces(text, line.Start, line.Start + line.Length, target))
                    yield return piece;
            }
        }
    }

    /// <summary>Runs of non-blank lines with the blank lines that follow them (a text's leading blank lines join the first).</summary>
    private static IEnumerable<(int Start, int Length)> Paragraphs(string text)
    {
        var start = 0;
        var sawContent = false;
        var inBlank = false;
        foreach (var line in Lines(text, 0, text.Length))
        {
            if (text.AsSpan(line.Start, line.Length).IsWhiteSpace())
            {
                inBlank = sawContent;
                continue;
            }
            if (inBlank)
            {
                yield return (start, line.Start - start);
                start = line.Start;
                inBlank = false;
            }
            sawContent = true;
        }
        if (start < text.Length)
            yield return (start, text.Length - start);
    }

    /// <summary>The lines of <c>text[from..to]</c>, each with its line break.</summary>
    private static IEnumerable<(int Start, int Length)> Lines(string text, int from, int to)
    {
        var start = from;
        while (start < to)
        {
            var end = text.IndexOf('\n', start, to - start);
            var next = end < 0 ? to : end + 1;
            yield return (start, next - start);
            start = next;
        }
    }

    /// <summary>A long line in pieces of at most <paramref name="target"/>, each ending after a space when it has one.</summary>
    private static IEnumerable<(int Start, int Length)> Pieces(string text, int from, int to, int target)
    {
        var start = from;
        while (to - start > target)
        {
            var end = start + target;
            var space = text.LastIndexOf(' ', end - 1, target);
            if (space > start + target / 2)
                end = space + 1;
            else if (char.IsHighSurrogate(text[end - 1]))
                end--;
            yield return (start, end - start);
            start = end;
        }
        if (start < to)
            yield return (start, to - start);
    }
}

/// <summary>What a section run looks for in its sources (C43.4).</summary>
public static class RetrievalQuery
{
    /// <summary>The longest query, in characters.</summary>
    public const int MaxChars = 2000;

    /// <summary>The section's title, instruction and current text, cut to <see cref="MaxChars"/>.</summary>
    public static string ForSection(string? title, string? instruction, IEnumerable<string> blockTexts)
    {
        var parts = new[] { title, instruction }.Concat(blockTexts).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim());
        return Cut(string.Join("\n", parts)) ?? string.Empty;
    }

    /// <summary>Trimmed and cut at a word boundary to <see cref="MaxChars"/>; null when blank.</summary>
    public static string? Cut(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;
        var text = query.Trim();
        if (text.Length <= MaxChars)
            return text;
        var space = text.LastIndexOfAny([' ', '\n', '\t'], MaxChars);
        var end = space > MaxChars / 2 ? space : MaxChars;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return text[..end].TrimEnd();
    }
}
