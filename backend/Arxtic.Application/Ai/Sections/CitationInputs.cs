namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// A resolved citation and the part of its quote whose numbers support new text (null when none).
/// <see cref="Unverifiable"/>: a cited web address, which nobody checks (C25.5). <see cref="Entry"/>: the feed entry the
/// quote is from.
/// </summary>
internal sealed record ResolvedQuote(ResolvedCitation Citation, string? Support, bool Unverifiable = false, DatedEntry? Entry = null);

/// <summary>The run's sources and upstream sections by key, with their text prepared for quote matching.</summary>
internal sealed class CitationInputs
{
    private readonly Dictionary<string, Input> _inputs = new(StringComparer.OrdinalIgnoreCase);

    public CitationInputs(SectionRunContext context)
    {
        foreach (var source in context.Sources)
            _inputs[source.Key] = new Input(source, null, Prepared.Of(source.VerifyText), DiffLines(source.VerifyDiff));
        foreach (var upstream in context.Upstream)
            _inputs[upstream.Key] = new Input(null, upstream, Prepared.Of(upstream.Markdown), []);
    }

    /// <summary>
    /// Whether <paramref name="text"/>, a source's current text, says <paramref name="quote"/>, as a citation is matched:
    /// a quote copied from a diff counts without its removed lines and markers.
    /// </summary>
    public static bool Says(string text, string quote)
    {
        var current = Prepared.Of(text);
        if (current.Contains(Prepared.Of(quote)))
            return true;
        var lines = quote.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (!lines.All(l => l[0] is '+' or '-' or ' '))
            return false;
        var kept = lines.Where(l => l[0] != '-').Select(l => Prepared.Of(l[1..])).ToList();
        return kept.Count > 0 && kept.All(current.Contains);
    }

    private static string? HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : null;

    /// <summary>The texts of the input <paramref name="key"/> names (none for an unknown key).</summary>
    public IEnumerable<string?> TextsOf(string key) =>
        _inputs.TryGetValue(key.Trim(), out var input) ? input.Texts() : [];

    public ResolvedQuote Resolve(PatchCitation citation, PatchOp op)
    {
        var key = citation.Source.Trim();
        var quote = citation.Quote.Length > BlockPatchSchema.MaxQuoteLength
            ? citation.Quote[..BlockPatchSchema.MaxQuoteLength]
            : citation.Quote;
        if (citation.Url is { } url)
            return new ResolvedQuote(new ResolvedCitation(url, HostOf(url), quote, null, null, null, url, null, false), null, Unverifiable: true);
        if (!_inputs.TryGetValue(key, out var input))
            return new ResolvedQuote(new ResolvedCitation(key, null, quote, null, null, null, null, null, false), null);

        var match = input.Match(citation.Quote);
        // Rule 3: text that only the removed lines hold supports a deletion, nothing else.
        var verified = match is not null && (op == PatchOp.Delete || match.Support is not null);
        var resolved = input.Source is { } source
            ? new ResolvedCitation(source.Key, source.Name, quote, source.SourceId, source.SnapshotId, null, source.Url, source.FetchedAt, verified, InText: !verified || match!.Support is not null)
            : new ResolvedCitation(input.Upstream!.Key, input.Upstream.Title, quote, null, null, input.Upstream.SectionId, null, null, verified, InText: !verified || match!.Support is not null);
        var support = verified ? match!.Support : null;
        return new ResolvedQuote(resolved, support, Entry: support is null ? null : input.EntryOf(support));
    }

    /// <summary>
    /// The diff's lines with their kind (<c>+</c>, <c>-</c>, context <c>' '</c>), and <c>@</c> for each hunk
    /// header, so lines of different hunks are never next to each other. File headers before the first hunk are
    /// skipped.
    /// </summary>
    private static List<DiffLine> DiffLines(string? diff)
    {
        if (string.IsNullOrEmpty(diff))
            return [];
        var lines = new List<DiffLine>();
        var inHunk = !diff.Contains("\n@@", StringComparison.Ordinal) && !diff.StartsWith("@@", StringComparison.Ordinal);
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
                lines.Add(new DiffLine('@', new Prepared("", "")));
            }
            else if (inHunk && line.Length > 0 && line[0] is '+' or '-' or ' ')
            {
                lines.Add(new DiffLine(line[0], Prepared.Of(line[1..])));
            }
        }
        return lines;
    }
}

/// <summary>A quote that verified, and the part of it that is current text (null when it is only in removed lines).</summary>
internal sealed record QuoteMatchResult(string? Support);

/// <summary>A text C2-normalized, exactly and loosely.</summary>
internal sealed record Prepared(string Exact, string Loose)
{
    public static Prepared Of(string text) => new(TextNormalization.Normalize(text), TextNormalization.NormalizeLoose(text));

    public bool Contains(Prepared quote) =>
        (quote.Exact.Length >= PatchValidator.MinQuoteLength && QuoteMatch.Contains(Exact, quote.Exact)) ||
        (quote.Loose.Length >= PatchValidator.MinQuoteLength && QuoteMatch.Contains(Loose, quote.Loose));

    public bool EqualsLine(Prepared quote) =>
        quote.Exact.Length >= PatchValidator.MinQuoteLength && (Exact == quote.Exact || (quote.Loose.Length > 0 && Loose == quote.Loose));
}

internal sealed record DiffLine(char Kind, Prepared Text);

internal sealed record Input(SourcePromptItem? Source, UpstreamPromptItem? Upstream, Prepared Current, List<DiffLine> Diff)
{
    /// <summary>Null when the quote doesn't verify against this input.</summary>
    public QuoteMatchResult? Match(string quote)
    {
        var lines = quote.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        // Rule 2: several lines, each a whole diff line of its kind, in the diff's order and next to each other.
        if (lines.Count > 1 && Diff.Count > 0 && lines.All(l => l[0] is '+' or '-' or ' '))
        {
            var quoted = lines.Select(l => new DiffLine(l[0], Prepared.Of(l[1..]))).ToList();
            var mixed = quoted.Any(l => l.Kind == '-') && quoted.Any(l => l.Kind == '+');
            if (FindInOrder(quoted, 0, -1, mixed))
            {
                var current = quoted.Where(l => l.Kind != '-').Select(l => l.Text.Exact).ToList();
                return new QuoteMatchResult(current.Count == 0 ? null : string.Join('\n', current));
            }
        }

        // Otherwise one contiguous passage, in the current text...
        var whole = Prepared.Of(quote);
        if (Current.Contains(whole))
            return new QuoteMatchResult(whole.Exact);
        if (lines.Count == 1 && Diff.Count > 0 && lines[0][0] is '+' or ' ' && Current.Contains(Prepared.Of(lines[0][1..])))
            return new QuoteMatchResult(lines[0][1..]);

        // ...or only in the removed lines (rule 3).
        var removed = lines.Count == 1 && lines[0][0] == '-' ? Prepared.Of(lines[0][1..]) : whole;
        return RemovedRuns().Any(run => run.Contains(removed)) ? new QuoteMatchResult(null) : null;
    }

    /// <summary>The texts a link may come from: a source's full text and address, or an upstream section's Markdown.</summary>
    public IEnumerable<string?> Texts() =>
        Source is { } source ? [source.VerifyText, source.Url] : [Upstream?.Markdown];

    /// <summary>The one feed entry that says <paramref name="quote"/>. Null when none does, or more than one.</summary>
    public DatedEntry? EntryOf(string quote)
    {
        _entries ??= Source is { } source ? DatedEntry.In(source.VerifyText) : [];
        if (_entries.Count == 0)
            return null;
        var prepared = Prepared.Of(quote);
        var saying = _entries.Where(e => e.Text.Contains(prepared)).Take(2).ToList();
        return saying.Count == 1 ? saying[0] : null;
    }

    private IReadOnlyList<DatedEntry>? _entries;

    /// <summary>
    /// Whether quoted lines <paramref name="next"/>.. follow the diff line at <paramref name="after"/>. In a quote
    /// that mixes removed and added lines, every removed line must be followed by its counterpart: the added line
    /// at the same position in the change block, as a side-by-side diff lines them up.
    /// </summary>
    private bool FindInOrder(List<DiffLine> quoted, int next, int after, bool mixed)
    {
        if (next == quoted.Count)
            return !(mixed && quoted[^1].Kind == '-');
        var line = quoted[next];
        var counterpart = mixed && next > 0 && quoted[next - 1].Kind == '-' ? Counterpart(after) : (int?)null;
        if (counterpart is -1 || (counterpart is not null && line.Kind != '+'))
            return false;
        for (var at = after + 1; at < Diff.Count; at++)
        {
            if (after >= 0 && !Adjacent(quoted[next - 1].Kind, line.Kind, after, at))
                break;
            if (counterpart is { } paired && at != paired)
                continue;
            if (Diff[at].Kind == line.Kind && Diff[at].Text.EqualsLine(line.Text) && FindInOrder(quoted, next + 1, at, mixed))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The position of the added line that pairs with the removed line at <paramref name="removed"/>: the k-th
    /// added line of its change block for the k-th removed one, or -1 when the block has fewer added lines.
    /// </summary>
    private int Counterpart(int removed)
    {
        var start = removed;
        while (start > 0 && Diff[start - 1].Kind is '-' or '+')
            start--;
        var removedLines = new List<int>();
        var addedLines = new List<int>();
        for (var at = start; at < Diff.Count && Diff[at].Kind is '-' or '+'; at++)
            (Diff[at].Kind == '-' ? removedLines : addedLines).Add(at);
        var k = removedLines.IndexOf(removed);
        return k >= 0 && k < addedLines.Count ? addedLines[k] : -1;
    }

    /// <summary>
    /// Two quoted lines are next to each other when only lines of the other change kind come between them:
    /// consecutive in the old view (context and <c>-</c>; only <c>+</c> lines between) or the new view (context and
    /// <c>+</c>; only <c>-</c> lines between). An old and a new line (<c>-</c> and <c>+</c>) are in no common
    /// view; they pair up when they're in the same change block, with only changed lines between them (as
    /// <c>-a -b +a' +b'</c> pairs <c>-b</c> with <c>+b'</c>). Never across context or a hunk boundary.
    /// </summary>
    private bool Adjacent(char first, char second, int from, int to)
    {
        var between = Diff.Skip(from + 1).Take(to - from - 1).Select(d => d.Kind).ToList();
        if (between.Count == 0)
            return true;
        bool Only(params char[] kinds) => between.All(kinds.Contains);
        if (first != ' ' && second != ' ' && first != second)
            return Only('+', '-');
        var inOld = first != '+' && second != '+';
        var inNew = first != '-' && second != '-';
        return (inOld && Only('+')) || (inNew && Only('-'));
    }

    /// <summary>Consecutive removed lines, each run as one text.</summary>
    private IEnumerable<Prepared> RemovedRuns()
    {
        var run = new List<string>();
        foreach (var line in Diff.Append(new DiffLine(' ', new Prepared("", ""))))
        {
            if (line.Kind == '-')
            {
                run.Add(line.Text.Exact);
                continue;
            }
            if (run.Count > 0)
                yield return Prepared.Of(string.Join('\n', run));
            run.Clear();
        }
    }
}
