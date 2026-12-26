using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState;
using UglyToad.PdfPig.Logging;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// A PDF page as PdfPig's page tree gives it, before anything on it is read: its dictionary and the resources it
/// inherits. <see cref="Factory"/> makes one without parsing the page's content, through PdfPig's public page factory.
/// </summary>
internal sealed record PdfPageContent(DictionaryToken Dictionary, IReadOnlyList<DictionaryToken> InheritedResources)
{
    public sealed class Factory : IPageFactory<PdfPageContent>
    {
        public PdfPageContent Create(int number, DictionaryToken dictionary, PageTreeMembers pageTreeMembers, NamedDestinations namedDestinations) =>
            new(dictionary, pageTreeMembers.ParentResources.ToList());
    }
}

/// <summary>
/// What reading one PDF page will run, measured before PdfPig reads it, since PdfPig can't be stopped inside a page and
/// its cost grows with what the page draws (every glyph becomes an object: 512 KiB of text took about 220 MB to read).
/// It's an upper bound. <b>Every decision PdfPig also makes is taken from PdfPig's own objects</b>, and wherever that
/// isn't possible the page is unmeasurable, so it isn't read:
/// <list type="bullet">
/// <item><b>Objects</b>: PdfPig's token scanner (its object streams, decryption, stream lengths and references), from
/// the page dictionary and inherited resources PdfPig's page tree gives.</item>
/// <item><b>Decoding</b>: PdfPig's own <see cref="PdfExtensions.Decode(StreamToken, ILookupFilterProvider, IPdfTokenScanner)"/>
/// with the filters PdfPig's lookup provider picks for the stream (so <c>/F</c>, <c>/DP</c>, indirect names and
/// whatever else PdfPig accepts), each capped by its type: Flate counted before it inflates; ASCII hex and 85; LZW and
/// RunLength only up to 4 KiB of input; any other filter on content is unmeasurable.</item>
/// <item><b>Operators</b>: PdfPig's own content parser and operation factory, with the document's stack depth and
/// lenient parsing, on the page's streams joined by a line break as PdfPig joins them.</item>
/// </list>
/// <para>
/// <b>The measure</b>: the decoded content; for each <c>Do</c>, the costliest XObject of that name the page can reach
/// (a form's own measure, anything else's raw bytes, which PdfPig copies on every draw); for each <c>gs</c>, the
/// costliest graphics state of that name's soft mask (copied on every <c>gs</c>); <see cref="InvocationBytes"/> for
/// each; and each Type3 glyph procedure once. The page can reach every resource dictionary on the way: its own,
/// inherited ones, and those of its forms, graphics states, Type3 fonts and patterns.
/// </para>
/// <para>
/// <b>Fonts</b> aren't measured here: <see cref="PdfStreamScan"/> marks every font program and character map in the
/// document for <see cref="BoundedPdfFilters"/>' smaller cap, and the ones this page reaches are marked again.
/// </para>
/// </summary>
internal sealed class PdfPageBudget
{
    /// <summary>What drawing an XObject or setting a graphics state costs, besides its bytes: PdfPig's work for each.</summary>
    public const int InvocationBytes = 256;

    /// <summary>Deepest forms drawn inside forms.</summary>
    public const int MaxFormDepth = 16;

    /// <summary>Most XObjects, graphics states, resource dictionaries and glyph procedures one page may reach.</summary>
    public const int MaxStreams = 256;

    /// <summary>Most bytes decoded to measure one page.</summary>
    public const long MaxMeasuredBytes = 8L * DocumentParser.MaxPageContentBytes;

    /// <summary>Largest LZW or RunLength stream decoded to be measured: their output can be thousands of times larger.</summary>
    private const int MaxExpandingFilterInput = 4 * 1024;

    private const long Over = DocumentParser.MaxPageContentBytes + 1L;

    /// <summary>The page can't be measured, so it isn't read.</summary>
    internal sealed class Unmeasurable(string why) : Exception(why);

    /// <summary>A stream decodes past the budget: the page is over it.</summary>
    private sealed class OverBudget() : Exception("Over the page budget.");

    private readonly IPdfTokenScanner _scanner;
    private readonly ILookupFilterProvider _pdfPigsFilters;
    private readonly BoundedPdfFilters _filters;
    private readonly ParsingOptions _options;

    // Per page.
    private readonly Dictionary<string, List<(IndirectReference Reference, StreamToken Stream)>> _xObjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DictionaryToken>> _graphicsStates = new(StringComparer.Ordinal);
    private readonly List<StreamToken> _glyphProcedures = [];
    private readonly Dictionary<IndirectReference, long> _formCosts = [];
    private readonly HashSet<IndirectReference> _measuring = [];
    private int _reached;
    private long _decoded;

    public PdfPageBudget(PdfDocument document, BoundedPdfFilters filters, ParsingOptions options)
    {
        _scanner = document.Structure.TokenScanner;
        _pdfPigsFilters = document.Structure.FilterProvider;
        _filters = filters;
        _options = options;
    }

    /// <summary>Whether reading <paramref name="page"/> runs within <see cref="DocumentParser.MaxPageContentBytes"/>.</summary>
    public bool Fits(PdfPageContent page)
    {
        _xObjects.Clear();
        _graphicsStates.Clear();
        _glyphProcedures.Clear();
        _formCosts.Clear();
        _measuring.Clear();
        _reached = 0;
        _decoded = 0;
        try
        {
            var resources = new List<DictionaryToken>();
            if (Optional<DictionaryToken>(page.Dictionary, "Resources") is { } own)
                resources.Add(own);
            resources.AddRange(page.InheritedResources);
            Reach(resources);

            var cost = MeasurePage(ContentStreams(page.Dictionary).ToList());
            foreach (var procedure in _glyphProcedures)
                cost = Add(cost, Measure(procedure, depth: 0));
            return cost <= DocumentParser.MaxPageContentBytes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Over the budget, unmeasurable, or an object PdfPig can't read: not read.
            return false;
        }
    }

    private static long Add(long a, long b) => Math.Min(Over, a + b);

    private void Count()
    {
        if (++_reached > MaxStreams)
            throw new Unmeasurable("The page reaches too many resources.");
    }

    /// <summary>
    /// Every resource the page can reach, from its resource dictionaries through those of its forms, graphics states'
    /// soft masks, Type3 fonts and patterns.
    /// </summary>
    private void Reach(List<DictionaryToken> start)
    {
        var pending = new Queue<DictionaryToken>(start);
        var forms = new HashSet<IndirectReference>();
        while (pending.TryDequeue(out var resources))
        {
            Count();
            foreach (var (name, entry) in Entries(resources, "XObject"))
            {
                if (entry is not IndirectReferenceToken reference || Resolve(entry) is not StreamToken stream)
                    throw new Unmeasurable("An XObject that isn't a stream.");
                Count();
                if (!_xObjects.TryGetValue(name, out var named))
                    _xObjects[name] = named = [];
                named.Add((reference.Data, stream));
                if (!IsImage(stream) && forms.Add(reference.Data) && Optional<DictionaryToken>(stream.StreamDictionary, "Resources") is { } inner)
                    pending.Enqueue(inner);
            }
            foreach (var (name, entry) in Entries(resources, "ExtGState"))
            {
                if (Resolve(entry) is not DictionaryToken state)
                    throw new Unmeasurable("A graphics state that isn't a dictionary.");
                Count();
                if (!_graphicsStates.TryGetValue(name, out var named))
                    _graphicsStates[name] = named = [];
                named.Add(state);
                if (Get(state, "Font") is ArrayToken { Data.Count: > 0 } font && Resolve(font.Data[0]) is DictionaryToken fontDictionary)
                    _filters.MarkFont(fontDictionary, _scanner);
                if (SoftMaskForm(state) is { } mask && Optional<DictionaryToken>(mask.StreamDictionary, "Resources") is { } inner)
                    pending.Enqueue(inner);
            }
            foreach (var (_, entry) in Entries(resources, "Font"))
            {
                if (Resolve(entry) is not DictionaryToken font)
                    continue;
                _filters.MarkFont(font, _scanner);
                if (Optional<NameToken>(font, "Subtype")?.Data != "Type3")
                    continue;
                foreach (var (_, procedure) in Entries(font, "CharProcs"))
                {
                    Count();
                    _glyphProcedures.Add(Resolve(procedure) as StreamToken ?? throw new Unmeasurable("A glyph procedure that isn't a stream."));
                }
                if (Optional<DictionaryToken>(font, "Resources") is { } inner)
                    pending.Enqueue(inner);
            }
            foreach (var (_, entry) in Entries(resources, "Pattern"))
            {
                var pattern = Resolve(entry) switch
                {
                    StreamToken stream => stream.StreamDictionary,
                    DictionaryToken dictionary => dictionary,
                    _ => throw new Unmeasurable("A pattern that isn't one.")
                };
                if (Optional<DictionaryToken>(pattern, "Resources") is { } inner)
                    pending.Enqueue(inner);
            }
        }
    }

    /// <summary>A resource category's entries (nulls dropped); none when the category is absent.</summary>
    private IEnumerable<(string Name, IToken Entry)> Entries(DictionaryToken dictionary, string key) =>
        Optional<DictionaryToken>(dictionary, key) is { } category
            ? category.Data.Where(e => e.Value is not NullToken).Select(e => (e.Key, e.Value)).ToList()
            : [];

    private bool IsImage(StreamToken stream) => Optional<NameToken>(stream.StreamDictionary, "Subtype")?.Data == "Image";

    /// <summary>A graphics state's soft mask form (<c>/SMask &lt;&lt; /G form &gt;&gt;</c>), when it has one.</summary>
    private StreamToken? SoftMaskForm(DictionaryToken state) =>
        Get(state, "SMask") is DictionaryToken mask ? Optional<StreamToken>(mask, "G") : null;

    /// <summary>The page's content streams' measure: decoded, joined by a line break, and parsed as one, as PdfPig does.</summary>
    private long MeasurePage(IReadOnlyList<StreamToken> streams)
    {
        var parts = new List<byte[]>(streams.Count);
        long length = 0;
        foreach (var stream in streams)
        {
            if (Decode(stream) is not { } part || (length += part.Length + 1) > DocumentParser.MaxPageContentBytes)
                return Over;
            parts.Add(part);
        }
        var content = new byte[length];
        var at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(content, at);
            at += part.Length;
            content[at++] = (byte)'\n';
        }
        return Running(content, depth: 0);
    }

    /// <summary>A form's or glyph procedure's measure: its decoded size, plus what each of its operators runs.</summary>
    private long Measure(StreamToken stream, int depth) =>
        Decode(stream) is { } content ? Running(content, depth) : Over;

    /// <summary>The content's size, plus each <c>Do</c>'s and <c>gs</c>'s cost, as PdfPig parses them.</summary>
    private long Running(byte[] content, int depth)
    {
        long cost = content.Length;
        foreach (var operation in Operations(content, _options))
        {
            if (cost > DocumentParser.MaxPageContentBytes)
                break;
            var run = operation switch
            {
                InvokeNamedXObject draw => XObjectCost(draw.Name.Data, depth),
                SetGraphicsStateParametersFromDictionary state => GraphicsStateCost(state.Name.Data),
                _ => null
            };
            if (run is { } each)
                cost = Add(cost, Add(each, InvocationBytes));
        }
        return Math.Min(Over, cost);
    }

    /// <summary>The costliest XObject named <paramref name="name"/>: a form's measure, anything else's raw bytes.</summary>
    private long? XObjectCost(string name, int depth) =>
        _xObjects.TryGetValue(name, out var candidates)
            ? candidates.Max(c => IsImage(c.Stream) ? ImageBytes(c.Stream) : FormCost(c.Reference, c.Stream, depth))
            : null;

    /// <summary>An image's raw bytes, with its masks', all of which PdfPig copies on every draw.</summary>
    private long ImageBytes(StreamToken image)
    {
        long bytes = image.Data.Length;
        foreach (var key in (string[])["SMask", "Mask"])
            if (Get(image.StreamDictionary, key) is StreamToken mask)
                bytes += mask.Data.Length;
        return Math.Min(Over, bytes);
    }

    /// <summary>The costliest soft mask a graphics state named <paramref name="name"/> holds (copied on every <c>gs</c>).</summary>
    private long? GraphicsStateCost(string name) =>
        _graphicsStates.TryGetValue(name, out var candidates)
            ? candidates.Max(state => SoftMaskForm(state) is { } mask ? Math.Min(Over, mask.Data.Length) : 0)
            : null;

    private long FormCost(IndirectReference reference, StreamToken form, int depth)
    {
        if (_formCosts.TryGetValue(reference, out var known))
            return known;
        if (depth >= MaxFormDepth)
            throw new Unmeasurable("Forms nested too deep.");
        if (!_measuring.Add(reference))
            throw new Unmeasurable("A form that draws itself.");
        var cost = Measure(form, depth + 1);
        _measuring.Remove(reference);
        return _formCosts[reference] = cost;
    }

    /// <summary>The page's <c>/Contents</c>: one stream, or an array of them.</summary>
    private IEnumerable<StreamToken> ContentStreams(DictionaryToken page) => Get(page, "Contents") switch
    {
        null => [],
        StreamToken stream => [stream],
        ArrayToken array => array.Data.Select(t => Resolve(t) as StreamToken ?? throw new Unmeasurable("Contents that aren't streams.")).ToList(),
        _ => throw new Unmeasurable("Contents that aren't streams.")
    };

    /// <summary>
    /// The stream as PdfPig decodes it (its own decode, with the filters its lookup provider picks), each filter capped
    /// at the budget; null when it's past it.
    /// </summary>
    private byte[]? Decode(StreamToken stream)
    {
        byte[] data;
        try
        {
            // A copy: decoding must never touch the stream's own bytes, which PdfPig reads again for the page.
            data = new StreamToken(stream.StreamDictionary, stream.Data.ToArray())
                .Decode(new MeasuringFilters(_pdfPigsFilters, DocumentParser.MaxPageContentBytes), _scanner).ToArray();
        }
        catch (OverBudget)
        {
            return null;
        }
        if (data.Length > DocumentParser.MaxPageContentBytes)
            return null;
        if ((_decoded += data.Length) > MaxMeasuredBytes)
            throw new Unmeasurable("Too much to decode to measure.");
        return data;
    }

    /// <summary>
    /// PdfPig's own choice of filters for a stream (by its lookup provider), each capped by its type before it decodes,
    /// for measuring.
    /// </summary>
    private sealed class MeasuringFilters(ILookupFilterProvider pdfPigs, long budget) : ILookupFilterProvider
    {
        public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary, IPdfTokenScanner scanner) => Cap(pdfPigs.GetFilters(dictionary, scanner));

        public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => Cap(pdfPigs.GetFilters(dictionary));

        public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => Cap(pdfPigs.GetNamedFilters(names));

        public IReadOnlyList<IFilter> GetAllFilters() => Cap(pdfPigs.GetAllFilters());

        private IReadOnlyList<IFilter> Cap(IReadOnlyList<IFilter> filters) => filters.Select(f => (IFilter)new Capped(f, budget)).ToList();

        private sealed class Capped(IFilter filter, long budget) : IFilter
        {
            public bool IsSupported => filter.IsSupported;

            public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
            {
                if (!filter.IsSupported)
                    throw new Unmeasurable("A filter PdfPig doesn't support.");
                switch (BoundedPdfFilters.Unwrap(filter))
                {
                    case FlateFilter:
                        if (BoundedPdfFilters.Inflated(input, budget) > budget)
                            throw new OverBudget();
                        break;
                    case LzwFilter or RunLengthFilter:
                        if (input.Length > MaxExpandingFilterInput)
                            throw new Unmeasurable("A large LZW or RunLength stream.");
                        break;
                    case AsciiHexDecodeFilter or Ascii85Filter:
                        break;
                    default:
                        throw new Unmeasurable("A filter content never uses.");
                }
                var output = filter.Decode(input, streamDictionary, filterProvider, filterIndex);
                return output.Length > budget ? throw new OverBudget() : output;
            }
        }
    }

    /// <summary>
    /// The operations PdfPig makes of <paramref name="content"/>: its own content parser and operation factory, with the
    /// document's stack depth and lenient parsing. Content it refuses can't be measured.
    /// </summary>
    internal static IReadOnlyList<IGraphicsStateOperation> Operations(ReadOnlyMemory<byte> content, ParsingOptions options)
    {
        var parser = new PageContentParser(ReflectionGraphicsStateOperationFactory.Instance, new StackDepthGuard(options.MaxStackDepth),
            options.UseLenientParsing);
        try
        {
            return parser.Parse(1, new MemoryInputBytes(content), QuietLog.Instance);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new Unmeasurable($"Content PdfPig can't parse: {ex.GetType().Name}.");
        }
    }

    /// <summary>The name each <c>Do</c> in <paramref name="content"/> draws, as PdfPig parses it with default options.</summary>
    internal static List<string> DrawnNames(ReadOnlyMemory<byte> content) =>
        Operations(content, new ParsingOptions()).OfType<InvokeNamedXObject>().Select(o => o.Name.Data).ToList();

    private sealed class QuietLog : ILog
    {
        public static readonly QuietLog Instance = new();
        public void Debug(string message) { }
        public void Debug(string message, Exception ex) { }
        public void Warn(string message) { }
        public void Error(string message) { }
        public void Error(string message, Exception ex) { }
    }

    /// <summary>A key's value, references followed; null only when the key is absent or null.</summary>
    private IToken? Get(DictionaryToken dictionary, string key) =>
        dictionary.Data.TryGetValue(key, out var token) && token is not NullToken ? Resolve(token) : null;

    /// <summary>A key's value as <typeparamref name="T"/>; null when absent; anything else can't be measured.</summary>
    private T? Optional<T>(DictionaryToken dictionary, string key) where T : class, IToken => Get(dictionary, key) switch
    {
        null => null,
        T value => value,
        _ => throw new Unmeasurable($"/{key} isn't a {typeof(T).Name}.")
    };

    /// <summary>The object a reference points to, following a few references in a row; one that can't be followed can't be measured.</summary>
    private IToken Resolve(IToken token)
    {
        for (var hops = 0; token is IndirectReferenceToken reference; hops++)
        {
            if (hops == 8)
                throw new Unmeasurable("Too many references in a row.");
            token = _scanner.Get(reference.Data)?.Data ?? throw new Unmeasurable("A reference to nothing.");
        }
        return token;
    }
}

/// <summary>
/// One pass over every object in a PDF's cross-reference table, before any page is read, for what PdfPig parses whole
/// wherever it's loaded from: it marks every font program and character map for <see cref="BoundedPdfFilters"/>' font
/// cap, and refuses the document when such a stream, or a PostScript calculator function, is past its cap with no
/// filter for that cap to apply to (an unfiltered stream never goes through a filter). Its work (and the font marking's)
/// is counted against <see cref="BoundedPdfFilters.MaxScanWork"/>, past which the document is refused, and checks the
/// parse's cancellation as it goes.
/// </summary>
internal static class PdfStreamScan
{
    /// <summary>Most objects looked at.</summary>
    public const int MaxObjects = 1_000_000;

    /// <summary>Why the document isn't read, or null.</summary>
    public static string? Refusal(PdfDocument document, BoundedPdfFilters filters, CancellationToken cancellationToken = default)
    {
        var scanner = document.Structure.TokenScanner;
        var references = document.Structure.CrossReferenceTable.ObjectOffsets.Keys.ToList();
        if (references.Count > MaxObjects)
            return $"it has more than {MaxObjects:N0} objects";
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            foreach (var reference in references)
            {
                filters.Work();
                IToken? token;
                try
                {
                    token = scanner.Get(reference)?.Data;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    continue; // An object PdfPig can't read either.
                }
                Visit(token, scanner, filters, depth: 0);
            }
        }
        catch (Exception ex) when (ex is PdfScanLimitException or PdfDecodeLimitException)
        {
            return ex.Message;
        }
        var pdfPigsFilters = document.Structure.FilterProvider;
        for (var i = 0; i < references.Count; i++)
        {
            if (i % 1024 == 0)
                cancellationToken.ThrowIfCancellationRequested();
            var reference = references[i];
            // Unfiltered as PdfPig sees it: its own lookup provider gives the stream no filter.
            if (Read(scanner, reference) is not StreamToken stream || Filters(pdfPigsFilters, stream, scanner) is not 0)
                continue;
            if (BoundedPdfFilters.CapFor(stream.StreamDictionary, filters) is var cap && cap < DocumentParser.MaxPdfStreamBytes
                && stream.Data.Length > cap)
                return $"it holds a font, character map or function of more than {cap / 1024} KB";
        }
        return null;
    }

    private static IToken? Read(IPdfTokenScanner scanner, IndirectReference reference)
    {
        try
        {
            return scanner.Get(reference)?.Data;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>How many filters PdfPig would decode the stream with; one it can't tell counts as filtered (it's capped).</summary>
    private static int Filters(ILookupFilterProvider pdfPigs, StreamToken stream, IPdfTokenScanner scanner)
    {
        try
        {
            return pdfPigs.GetFilters(stream.StreamDictionary, scanner).Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return 1;
        }
    }

    /// <summary>Every dictionary in an object (direct ones inside it too), as a font, a descendant font or a descriptor.</summary>
    private static void Visit(IToken? token, IPdfTokenScanner scanner, BoundedPdfFilters filters, int depth)
    {
        if (depth > 16)
            return;
        filters.Work();
        switch (token)
        {
            case StreamToken stream:
                Visit(stream.StreamDictionary, scanner, filters, depth + 1);
                break;
            case DictionaryToken dictionary:
                filters.MarkFont(dictionary, scanner);
                foreach (var value in dictionary.Data.Values)
                    if (value is DictionaryToken or ArrayToken)
                        Visit(value, scanner, filters, depth + 1);
                break;
            case ArrayToken array:
                foreach (var value in array.Data)
                    if (value is DictionaryToken or ArrayToken)
                        Visit(value, scanner, filters, depth + 1);
                break;
        }
    }
}
