using System.Text;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;
using Arxtic.Domain.Assistant;

namespace Arxtic.Application.Assistant;

/// <summary>
/// What one request has read, by the keys the model uses (C28.3): sources <c>s1</c>, <c>s2</c>… (numbered as they
/// first appear: chosen, listed or read), other documents <c>d1</c>, <c>d2</c>… (from search), and the document's own
/// blocks by ID. Raw IDs of other documents and sources never reach the model, so it can only name what this request
/// has shown it. Citations are verified against the text actually read, with C8's quote rules.
/// </summary>
public sealed partial class AssistantMaterial(Guid documentId)
{
    private sealed class Source(Guid id, string key, string name, string? url)
    {
        public Guid Id { get; } = id;
        public string Key { get; } = key;
        public string Name { get; } = name;
        public string? Url { get; } = url;
        public StringBuilder Text { get; } = new();
    }

    private sealed class Document(Guid id, string key, string title)
    {
        public Guid Id { get; } = id;
        public string Key { get; } = key;
        public string Title { get; } = title;
        public StringBuilder Text { get; } = new();
    }

    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Source> _sourcesById = [];
    private readonly Dictionary<string, Document> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Document> _documentsById = [];
    private readonly Dictionary<string, AssistantBlock> _blocks = new(StringComparer.Ordinal);

    /// <summary>The document the request is about.</summary>
    public Guid DocumentId { get; } = documentId;

    /// <summary>The source's key, given the first time it appears.</summary>
    public string SourceKey(Guid id, string name, string? url)
    {
        if (_sourcesById.TryGetValue(id, out var known))
            return known.Key;
        var source = new Source(id, $"s{_sourcesById.Count + 1}", name, url);
        _sources[source.Key] = source;
        _sourcesById[id] = source;
        return source.Key;
    }

    public void AddSourceText(Guid id, string text)
    {
        if (_sourcesById.TryGetValue(id, out var source))
            source.Text.Append(text).Append('\n');
    }

    /// <summary>Another document's key, given the first time it appears.</summary>
    public string DocumentKey(Guid id, string title)
    {
        if (_documentsById.TryGetValue(id, out var known))
            return known.Key;
        var document = new Document(id, $"d{_documentsById.Count + 1}", title);
        _documents[document.Key] = document;
        _documentsById[id] = document;
        return document.Key;
    }

    /// <summary>Blocks read: the document's own (by ID, for citations and base hashes), or another document's text.</summary>
    public void AddBlocks(Guid documentId, IEnumerable<AssistantBlock> blocks)
    {
        if (documentId == DocumentId)
        {
            foreach (var block in blocks)
                _blocks[block.Id] = block;
        }
        else
        {
            foreach (var block in blocks)
                AddDocumentText(documentId, block.Markdown);
        }
    }

    /// <summary>Text of another document this request has shown: a block of it, or what a search found in it.</summary>
    public void AddDocumentText(Guid documentId, string text)
    {
        if (_documentsById.TryGetValue(documentId, out var document))
            document.Text.Append(text).Append("\n\n");
    }

    /// <summary>A block of the document read so far.</summary>
    public AssistantBlock? Block(string id) => _blocks.GetValueOrDefault(id);

    /// <summary>
    /// The document a tool argument names: none, <c>current</c> or the document's own ID is the document; <c>d1</c>…
    /// one search found. Anything else isn't something this request has shown.
    /// </summary>
    public bool TryDocument(string? argument, out Guid id)
    {
        var value = argument?.Trim();
        if (string.IsNullOrEmpty(value) || value == "current" || (Guid.TryParse(value, out var parsed) && parsed == DocumentId))
        {
            id = DocumentId;
            return true;
        }
        if (_documents.TryGetValue(value, out var document) || (Guid.TryParse(value, out parsed) && _documentsById.TryGetValue(parsed, out document)))
        {
            id = document.Id;
            return true;
        }
        id = Guid.Empty;
        return false;
    }

    /// <summary>The source a tool argument names: a key (<c>s1</c>…) or the ID of a source this request has shown.</summary>
    public bool TrySource(string? argument, out Guid id)
    {
        var value = argument?.Trim() ?? "";
        if (_sources.TryGetValue(value, out var source) || (Guid.TryParse(value, out var parsed) && _sourcesById.TryGetValue(parsed, out source)))
        {
            id = source.Id;
            return true;
        }
        id = Guid.Empty;
        return false;
    }

    /// <summary>The name of a source by its key or ID, for a step's label.</summary>
    public string? SourceName(Guid id) => _sourcesById.GetValueOrDefault(id)?.Name;

    /// <summary>The key of another document this request has shown, and its title.</summary>
    public (string Key, string Title)? DocumentOf(Guid id) =>
        _documentsById.TryGetValue(id, out var document) ? (document.Key, document.Title) : null;

    /// <summary>A source's key and its ID, when this request has shown it.</summary>
    public Guid? SourceIdOf(string? key) => key is not null && _sources.TryGetValue(key.Trim(), out var source) ? source.Id : null;

    /// <summary>An answer's citation, checked against what was read (C28.3); an unknown key or a quote not found is unverified.</summary>
    public AssistantCitation Verify(StepCitation citation)
    {
        var key = citation.Key.Trim();
        var quote = citation.Quote.Length <= BlockPatchSchema.MaxQuoteLength ? citation.Quote : citation.Quote[..BlockPatchSchema.MaxQuoteLength];
        if (_sources.TryGetValue(key, out var source))
            return new AssistantCitation(key, quote, Found(source.Text.ToString(), quote), source.Name, source.Id, null, null, source.Url);
        if (_documents.TryGetValue(key, out var document))
            return new AssistantCitation(key, quote, Found(document.Text.ToString(), quote), document.Title, null, document.Id, null, null);
        if (_blocks.TryGetValue(key, out var block))
            return new AssistantCitation(key, quote, Found(block.Markdown, quote), null, null, DocumentId, block.Id, null);
        return new AssistantCitation(key, quote, false, null, null, null, null, null);
    }

    /// <summary>
    /// An edit's citations for the validator: a source key becomes the source's ID (checked against its latest
    /// snapshot, C25.5). Other documents and the document's own blocks aren't citation kinds an edit can carry, so those
    /// are left out (an assistant edit without a citation isn't flagged for it, C25.5).
    /// </summary>
    public IReadOnlyList<PatchCitation> EditCitations(IEnumerable<PatchCitation> citations) =>
        citations.Select(c => SourceIdOf(c.Source) is { } id ? new PatchCitation(id.ToString(), Cut(c.Quote)) : null)
            .OfType<PatchCitation>().Take(10).ToList();

    /// <summary>Whether a quote is found in a text read, with C8's rules: C2 normalization, at least 8 characters, on boundaries, loosely.</summary>
    public static bool Found(string text, string quote)
    {
        var exactQuote = TextNormalization.Normalize(quote);
        var looseQuote = TextNormalization.NormalizeLoose(quote);
        if (exactQuote.Length < PatchValidator.MinQuoteLength && looseQuote.Length < PatchValidator.MinQuoteLength)
            return false;
        var exact = TextNormalization.RemoveStrikethrough(TextNormalization.Normalize(text));
        return (exactQuote.Length >= PatchValidator.MinQuoteLength && QuoteMatch.Contains(exact, exactQuote))
               || (looseQuote.Length >= PatchValidator.MinQuoteLength && QuoteMatch.Contains(TextNormalization.NormalizeLoose(text), looseQuote));
    }

    /// <summary>Every web address in what was read (sources' text and URLs, documents, blocks), for an answer's links.</summary>
    public bool Mentions(string url)
    {
        if (_sources.Values.Any(s => s.Url == url || s.Text.ToString().Contains(url, StringComparison.Ordinal)))
            return true;
        return _documents.Values.Any(d => d.Text.ToString().Contains(url, StringComparison.Ordinal))
               || _blocks.Values.Any(b => b.Markdown.Contains(url, StringComparison.Ordinal));
    }

    private static string Cut(string quote) => quote.Length <= BlockPatchSchema.MaxQuoteLength ? quote : quote[..BlockPatchSchema.MaxQuoteLength];

    /// <summary>Addresses an answer may link to, at most (<see cref="AllowedLinks"/>).</summary>
    public const int MaxAllowedLinks = 200;

    /// <summary>
    /// Whether an answer may link to <paramref name="url"/> (C28.3): it is in the person's prompt or in something read
    /// this request. A <c>mailto:</c> address counts when the address itself is.
    /// </summary>
    public bool Allows(string url, string prompt)
    {
        if (url.Length == 0)
            return false;
        if (prompt.Contains(url, StringComparison.Ordinal) || Mentions(url))
            return true;
        return url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && url.Length > 7
               && (prompt.Contains(url[7..], StringComparison.Ordinal) || Mentions(url[7..]));
    }

    /// <summary>
    /// The addresses <paramref name="texts"/> (an answer, a summary) link to, in every Markdown form (inline, reference,
    /// autolink, bare address, <c>www.</c>, email), that they may link to (<see cref="Allows"/>), as the links'
    /// <c>href</c>s: the web app keeps a link only when its parsed <c>href</c> is one of them (C28.3). Each is checked,
    /// so extra forms (an address with and without its trailing punctuation) cost nothing.
    /// </summary>
    public IReadOnlyList<string> AllowedLinks(IEnumerable<string?> texts, string prompt)
    {
        var allowed = new List<string>();
        void Add(string href)
        {
            if (allowed.Count < MaxAllowedLinks && href.Length <= 2000 && !allowed.Contains(href))
                allowed.Add(href);
        }
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text))
                continue;
            var candidates = new List<string>();
            candidates.AddRange(MarkdownLink().Matches(text).Select(m => m.Groups[3].Value));
            candidates.AddRange(ReferenceDefinition().Matches(text).Select(m => m.Groups[2].Value));
            candidates.AddRange(Autolink().Matches(text).Select(m => m.Groups[1].Value));
            foreach (Match m in BareAddress().Matches(text))
                candidates.AddRange(Trimmings(m.Value));
            candidates.AddRange(Email().Matches(text).Select(m => "mailto:" + m.Value));
            foreach (var candidate in candidates.Distinct(StringComparer.Ordinal).Where(c => Allows(c, prompt)))
            {
                Add(candidate);
                // GFM links www.example.com to http://www.example.com.
                if (candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                    Add("http://" + candidate);
            }
        }
        return allowed;
    }

    /// <summary>
    /// The answer (or summary) with its links to addresses nobody gave (not in the person's prompt nor in anything read)
    /// made plain text: an inline link or image becomes its text, a reference definition is removed (its references then
    /// read as text), and an autolink, a bare address or an email address has what would link it escaped (<c>:\/\/</c>,
    /// <c>www\.</c>, <c>\@</c>), which reads the same. A model may not invent where a reader goes. The web app's check on
    /// the parsed answer against <see cref="AllowedLinks"/> is the gate; this keeps the stored Markdown safe for API callers.
    /// </summary>
    public string UnlinkInvented(string answer, string prompt)
    {
        var text = MarkdownLink().Replace(answer, m => Allows(m.Groups[3].Value, prompt) ? m.Value : m.Groups[2].Value);
        text = ReferenceDefinition().Replace(text, m => Allows(m.Groups[2].Value, prompt) ? m.Value : string.Empty);
        text = Autolink().Replace(text, m => Allows(m.Groups[1].Value, prompt) ? m.Value : Defang(m.Groups[1].Value));
        text = BareAddress().Replace(text, m =>
        {
            // Where GFM ends the link. A prefix of an allowed address is allowed too (it is in the same text).
            var url = Trimmings(m.Value)[^1];
            return Allows(url, prompt) ? m.Value : Defang(url) + m.Value[url.Length..];
        });
        return Email().Replace(text, m => Allows("mailto:" + m.Value, prompt) ? m.Value : Defang(m.Value));
    }

    /// <summary>An address as text no Markdown autolink picks up; the escapes read as the characters.</summary>
    private static string Defang(string address) =>
        WwwPrefix().Replace(address.Replace("://", @":\/\/", StringComparison.Ordinal), "$1\\.").Replace("@", @"\@", StringComparison.Ordinal);

    /// <summary>A bare address, then shorter by its trailing punctuation one character at a time, as GFM ends an autolink.</summary>
    private static List<string> Trimmings(string match)
    {
        var forms = new List<string> { match };
        var url = match;
        while (url.Length > 0)
        {
            var last = url[^1];
            var trim = "?!.,:;*_~'\"".Contains(last)
                       || (last == ')' && url.Count(c => c == '(') < url.Count(c => c == ')'))
                       || (last == ']' && url.Count(c => c == '[') < url.Count(c => c == ']'));
            if (!trim)
                break;
            url = url[..^1];
            forms.Add(url);
        }
        return forms;
    }

    /// <summary>An inline link or image: <c>[text](url "title")</c>, a title in any of its quotes, the address in angle brackets or not.</summary>
    [GeneratedRegex(@"(!?)\[((?:[^\[\]]|\[[^\[\]]*\]){0,500})\]\(\s*<?([^\s<>]{1,2000}?)>?(?:\s+(?:""[^""]*""|'[^']*'|\([^()]*\)))?\s*\)")]
    private static partial Regex MarkdownLink();

    /// <summary>A reference definition, <c>[label]: url "title"</c>, on its own line.</summary>
    [GeneratedRegex(@"^[ ]{0,3}\[([^\]\n]{1,999})\]:[ \t]*<?([^\s>]{1,2000})>?[^\n]*$", RegexOptions.Multiline)]
    private static partial Regex ReferenceDefinition();

    /// <summary>An autolink, <c>&lt;scheme:…&gt;</c>.</summary>
    [GeneratedRegex(@"<([A-Za-z][A-Za-z0-9+.\-]{1,31}:[^\s<>]{1,2000})>")]
    private static partial Regex Autolink();

    /// <summary>What GFM links without any markup: <c>http(s)://</c>, <c>ftp://</c> or <c>www.</c>, up to whitespace.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9\\])(?:(?:https?|ftp)://|www\.)[^\s<>""'`]{1,2000}", RegexOptions.IgnoreCase)]
    private static partial Regex BareAddress();

    /// <summary>An email address, which GFM links as <c>mailto:</c>.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._+\-\\/:])[A-Za-z0-9._+\-]{1,64}@[A-Za-z0-9\-]{1,63}(?:\.[A-Za-z0-9\-]{1,63})+")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?i)\b(www)\.")]
    private static partial Regex WwwPrefix();
}
