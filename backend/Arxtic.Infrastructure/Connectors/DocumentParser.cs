using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Arxtic.Application.Connectors;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Parses uploaded documents (PDF, CSV, TXT) into text.
/// PDF parsing uses PdfPig (pure .NET, no native dependencies). A PDF is read page by page, and the reading stops
/// between pages once the text passes <see cref="MaxOutputChars"/>, after <see cref="MaxPdfPages"/> pages, or past
/// <see cref="MaxPdfAllocationBytes"/> allocated (the text so far is kept, with a marker), and when the token is
/// cancelled. PdfPig can't be stopped inside a page, so a page is read only when <see cref="PdfPageBudget"/> measures
/// what it draws within <see cref="MaxPageContentBytes"/> (else it's skipped, with a note), and what any page can
/// decode is bounded by <see cref="BoundedPdfFilters"/>.
/// </summary>
public class DocumentParser : IDocumentParser
{
    private readonly ILogger<DocumentParser> _logger;

    private static readonly string[] SupportedExtensions = [".pdf", ".csv", ".txt"];
    private const int MaxFileSizeBytes = IDocumentParser.MaxFileBytes;

    /// <summary>Most characters of parsed output; the rest is cut with a marker.</summary>
    public const int MaxOutputChars = 100_000;

    /// <summary>Most PDF pages read.</summary>
    public const int MaxPdfPages = 500;

    /// <summary>Most bytes a PDF's reading may allocate (on its thread, all pages together) before it stops.</summary>
    public const long MaxPdfAllocationBytes = 1024L * 1024 * 1024;

    /// <summary>Largest one stream of a PDF may decode to (a page's content, a font).</summary>
    public const int MaxPdfStreamBytes = 64 * 1024 * 1024;

    /// <summary>Most bytes a PDF's streams may decode to, all together.</summary>
    public const long MaxPdfDecodedBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Largest one font program, character map or function may decode to: PdfPig parses them whole, so past it the font
    /// is refused and PdfPig reads its text with a stand-in font. A subset font is kilobytes; a whole CJK font is a few MB.
    /// </summary>
    public const int MaxFontStreamBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Largest PostScript calculator function (<c>/FunctionType 4</c>) read: PdfPig parses one at about 130 bytes a byte,
    /// and a real one is a few hundred bytes.
    /// </summary>
    public const int MaxPostScriptFunctionBytes = 64 * 1024;

    /// <summary>
    /// Most drawing instructions one PDF page may run (<see cref="PdfPageBudget"/>: its content, and its forms each time
    /// they're drawn); a page past it is skipped unread. A page of text holds a few kilobytes of them; 512 KiB of text
    /// takes PdfPig about 220 MB and a second or two to read.
    /// </summary>
    public const int MaxPageContentBytes = 512 * 1024;

    private readonly PdfTextExtractor? _pdf;

    /// <param name="pdf">Reads PDFs (in a child process, <c>Sources:Pdf</c>); without it, they're read in this process.</param>
    public DocumentParser(ILogger<DocumentParser> logger, PdfTextExtractor? pdf = null)
    {
        _logger = logger;
        _pdf = pdf;
    }

    public bool IsSupported(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return SupportedExtensions.Contains(ext);
    }

    public async Task<DocumentParseResult> ParseAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
    {
        if (!IsSupported(fileName))
            throw new SourceReadException($"Unsupported file type: {Path.GetExtension(fileName)}. Supported: PDF, CSV, TXT.");

        // Read into memory (with size guard)
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        var sizeBytes = (int)memoryStream.Length;

        if (sizeBytes > MaxFileSizeBytes)
            throw new SourceReadException($"File too large ({sizeBytes / (1024 * 1024)}MB). Maximum allowed: {MaxFileSizeBytes / (1024 * 1024)}MB.");

        if (sizeBytes == 0)
            throw new SourceReadException("File is empty.");

        memoryStream.Position = 0;

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var text = ext switch
        {
            ".pdf" => _pdf is null ? ParsePdf(memoryStream, cancellationToken) : await _pdf.ExtractAsync(memoryStream.ToArray(), cancellationToken),
            ".csv" => TableText.FromCsv(await ReadTextAsync(memoryStream, cancellationToken)),
            ".txt" => await ReadTextAsync(memoryStream, cancellationToken),
            _ => throw new SourceReadException($"Unsupported extension: {ext}")
        };

        // Truncate if needed
        if (text.Length > MaxOutputChars)
        {
            text = text[..MaxOutputChars] + $"\n\n[... document truncated at {MaxOutputChars:N0} characters ...]";
        }

        _logger.LogInformation(
            "Parsed document {FileName} ({FileType}, {SizeBytes} bytes) -> {TextLength} chars",
            fileName, ext, sizeBytes, text.Length);

        return new DocumentParseResult(text, ext.TrimStart('.'), sizeBytes);
    }

    /// <summary>
    /// The PDF's text, page by page. Between pages: cancellation is checked, and the reading stops once the text is
    /// past <see cref="MaxOutputChars"/> (the caller cuts it there), after <see cref="MaxPdfPages"/> pages, or past
    /// <see cref="MaxPdfAllocationBytes"/> allocated on this thread (synchronous, so PdfPig's work is counted here). A page
    /// that would draw more than <see cref="MaxPageContentBytes"/> is skipped, with a note in its place.
    /// </summary>
    internal static string ParsePdf(MemoryStream stream, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var filters = new BoundedPdfFilters();
        var options = new ParsingOptions { FilterProvider = filters };
        using var document = PdfDocument.Open(stream.ToArray(), options);
        // What PdfPig parses whole, wherever it's loaded from: marked for the font cap, or the document refused.
        filters.Cancellation = cancellationToken;
        if (PdfStreamScan.Refusal(document, filters, cancellationToken) is { } refusal)
            throw new SourceReadException($"PDF isn't read: {refusal}.");
        document.AddPageFactory(new PdfPageContent.Factory());
        var budget = new PdfPageBudget(document, filters, options);

        var pages = document.NumberOfPages;
        string? stoppedEarly = null;
        for (var number = 1; number <= pages; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Past the cut, with room for the whitespace trimmed below.
            if (sb.Length > MaxOutputChars + 1024)
                break;
            if (number > MaxPdfPages)
            {
                stoppedEarly = $"after {MaxPdfPages} pages";
                break;
            }
            if (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore > MaxPdfAllocationBytes)
            {
                stoppedEarly = $"after {Pages(number - 1)}, which took more than {MaxPdfAllocationBytes / (1024 * 1024)} MB of memory to read";
                break;
            }

            // Measured first: PdfPig can't be stopped inside a page.
            if (!budget.Fits(document.GetPage<PdfPageContent>(number)))
            {
                sb.AppendLine($"[Page {number} wasn't read: it draws more than {MaxPageContentBytes / 1024} KB of content.]");
                sb.AppendLine();
                continue;
            }

            string pageText;
            try
            {
                pageText = document.GetPage(number).Text;
            }
            catch (PdfDecodeLimitException limit)
            {
                stoppedEarly = $"after {Pages(number - 1)} ({limit.Message})";
                break;
            }
            if (!string.IsNullOrWhiteSpace(pageText))
            {
                sb.AppendLine(pageText);
                sb.AppendLine(); // Blank line between pages
            }
        }

        var result = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(result))
            throw new SourceReadException(stoppedEarly is null
                ? "PDF contains no extractable text. It may be scanned/image-based."
                : $"PDF has no extractable text {stoppedEarly}.");

        return stoppedEarly is null || result.Length > MaxOutputChars
            ? result
            : result + $"\n\n[... document truncated {stoppedEarly} ...]";
    }

    private static string Pages(int count) => count == 1 ? "1 page" : $"{count} pages";

    private static async Task<string> ReadTextAsync(MemoryStream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(content))
            throw new SourceReadException("The file has no text.");

        return content.Trim();
    }
}

/// <summary>
/// PdfPig's filters, bounded per document. A Flate stream is first inflated into nothing, only counted, and refused
/// past its cap before PdfPig inflates it into memory (a few megabytes of deflate can hold gigabytes): a font program
/// or character map's <see cref="DocumentParser.MaxFontStreamBytes"/>, anything else's
/// <see cref="DocumentParser.MaxPdfStreamBytes"/>. Every filter's output counts toward
/// <see cref="DocumentParser.MaxPdfDecodedBytes"/>.
/// A refusal throws <see cref="PdfDecodeLimitException"/>. For a font's program, PdfPig reads the page with a stand-in
/// font; anywhere else it fails the page, and the reading ends there, keeping the pages before it with a marker, as at
/// the page cap. (A page's own content is measured before it's read, by <see cref="PdfPageBudget"/>, within a far
/// smaller budget.)
/// </summary>
internal sealed class BoundedPdfFilters(long maxScanWork = BoundedPdfFilters.MaxScanWork) : IFilterProvider
{
    private readonly IFilterProvider _inner = DefaultFilterProvider.Instance;
    private long _decoded;

    /// <summary>
    /// Most units of work (an object, a dictionary or array, a reference followed, a font marked) the document scan and
    /// the font marking may take in one document: a real PDF of a few megabytes needs well under a million.
    /// </summary>
    public const long MaxScanWork = 5_000_000;

    private long _scanWork;

    /// <summary>The fonts' parts already followed by reference: each is marked once per document, so a shared one can't fan out.</summary>
    private readonly HashSet<UglyToad.PdfPig.Core.IndirectReference> _fontsFollowed = [];

    /// <summary>The parse's cancellation, which the document scan and the font marking check as they go.</summary>
    public CancellationToken Cancellation { get; set; }

    /// <summary>One unit of scan or marking work: past <c>maxScanWork</c>, it stops; every 1,024, cancellation is checked.</summary>
    internal void Work()
    {
        if (++_scanWork > maxScanWork)
            throw new PdfScanLimitException($"looking through it takes more than {maxScanWork:N0} steps");
        if ((_scanWork & 1023) == 0)
            Cancellation.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The dictionaries of the font programs and character maps in the document (<see cref="PdfStreamScan"/> marks every
    /// one before a page is read, and <see cref="PdfPageBudget"/> each page's again; compared by their entries).
    /// </summary>
    public HashSet<DictionaryToken> FontStreams { get; } = [];

    /// <summary>
    /// What a stream may decode to, by what PdfPig will make of it: a font program or character map (marked, or with a
    /// font file's or CMap's own keys) <see cref="DocumentParser.MaxFontStreamBytes"/>, since PdfPig parses them whole and
    /// reads the page with a stand-in font when one is refused; a PostScript calculator function (<c>/FunctionType 4</c>,
    /// the key PdfPig itself goes by) <see cref="DocumentParser.MaxPostScriptFunctionBytes"/>, and any other function
    /// the font cap; anything else <see cref="DocumentParser.MaxPdfStreamBytes"/>.
    /// </summary>
    internal static long CapFor(DictionaryToken dictionary, BoundedPdfFilters filters)
    {
        if (dictionary.Data.TryGetValue("FunctionType", out var functionType) && functionType is NumericToken function)
            return function.Int == 4 ? DocumentParser.MaxPostScriptFunctionBytes : DocumentParser.MaxFontStreamBytes;
        return filters.FontStreams.Contains(dictionary) || LooksLikeAFontProgram(dictionary)
            ? DocumentParser.MaxFontStreamBytes
            : DocumentParser.MaxPdfStreamBytes;
    }

    /// <summary>A font file's own keys (<c>/Length1</c> to <c>/Length3</c>, a <c>FontFile3</c> subtype) or a CMap's.</summary>
    private static bool LooksLikeAFontProgram(DictionaryToken dictionary) =>
        dictionary.Data.ContainsKey("Length1") || dictionary.Data.ContainsKey("Length2") || dictionary.Data.ContainsKey("Length3")
        || dictionary.Data.ContainsKey("CMapName")
        || (dictionary.Data.TryGetValue("Subtype", out var subtype) && subtype is NameToken { Data: "Type1C" or "CIDFontType0C" or "OpenType" })
        || (dictionary.Data.TryGetValue("Type", out var type) && type is NameToken { Data: "CMap" });

    /// <summary>The filter a <see cref="BoundedPdfFilters"/> filter wraps (or the filter itself), to tell its type.</summary>
    internal static IFilter Unwrap(IFilter filter) => filter is Bounded bounded ? bounded.Inner : filter;

    /// <summary>
    /// Marks the streams PdfPig parses whole for a font: <paramref name="dictionary"/>'s <c>FontFile</c>, <c>FontFile2</c>,
    /// <c>FontFile3</c>, <c>ToUnicode</c>, <c>CIDToGIDMap</c>, a Type0 font's <c>Encoding</c> stream, and those of its
    /// <c>FontDescriptor</c> and <c>DescendantFonts</c>. A part PdfPig couldn't read either is left alone. A descriptor or
    /// descendant reached by reference is followed once per document (shared by the scan and every page's reach), so
    /// fonts that name each other many times over cost one visit each; every step is a unit of <see cref="Work"/>.
    /// </summary>
    internal void MarkFont(DictionaryToken dictionary, IPdfTokenScanner scanner, int depth = 0)
    {
        Work();
        foreach (var key in (string[])["FontFile", "FontFile2", "FontFile3", "ToUnicode", "CIDToGIDMap", "Encoding"])
            if (dictionary.Data.TryGetValue(key, out var value) && FontPart(value, scanner) is StreamToken stream)
                FontStreams.Add(stream.StreamDictionary);
        // Deeper than a Type0 font's descendant's descriptor, nothing is a font's part.
        if (depth >= 4)
            return;
        if (dictionary.Data.TryGetValue("FontDescriptor", out var descriptor) && FirstVisit(descriptor)
            && FontPart(descriptor, scanner) is DictionaryToken d)
            MarkFont(d, scanner, depth + 1);
        if (dictionary.Data.TryGetValue("DescendantFonts", out var descendants) && FirstVisit(descendants)
            && FontPart(descendants, scanner) is ArrayToken fonts)
            foreach (var font in fonts.Data)
                if (FirstVisit(font) && FontPart(font, scanner) is DictionaryToken descendant)
                    MarkFont(descendant, scanner, depth + 1);
    }

    /// <summary>A direct part is always new (it can't be shared); a reference only the first time it's met.</summary>
    private bool FirstVisit(IToken token) => token is not IndirectReferenceToken reference || _fontsFollowed.Add(reference.Data);

    /// <summary>A font's part, references followed; null when PdfPig couldn't read it either.</summary>
    private IToken? FontPart(IToken token, IPdfTokenScanner scanner)
    {
        for (var hops = 0; token is IndirectReferenceToken reference; hops++)
        {
            Work();
            if (hops == 32)
                throw new PdfDecodeLimitException("a font is reached through too many references");
            try
            {
                if (scanner.Get(reference.Data)?.Data is not { } next)
                    return null;
                token = next;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return null;
            }
        }
        return token;
    }

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => Wrap(_inner.GetFilters(dictionary));

    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => Wrap(_inner.GetNamedFilters(names));

    public IReadOnlyList<IFilter> GetAllFilters() => Wrap(_inner.GetAllFilters());

    private IReadOnlyList<IFilter> Wrap(IReadOnlyList<IFilter> filters) => filters.Select(f => (IFilter)new Bounded(f, this)).ToList();

    private void Count(int bytes)
    {
        _decoded += bytes;
        if (_decoded > DocumentParser.MaxPdfDecodedBytes)
            throw new PdfDecodeLimitException(
                $"its streams decode to more than {DocumentParser.MaxPdfDecodedBytes / (1024 * 1024)} MB");
    }

    /// <summary>
    /// How far <paramref name="input"/> inflates, up to just past <paramref name="cap"/>: as zlib (its 2-byte header
    /// skipped) and as raw deflate, the larger, so whichever way PdfPig reads it is covered.
    /// </summary>
    internal static long Inflated(ReadOnlyMemory<byte> input, long cap) => Math.Max(Inflated(input, 2, cap), Inflated(input, 0, cap));

    private static long Inflated(ReadOnlyMemory<byte> input, int skip, long cap)
    {
        if (input.Length <= skip)
            return 0;
        var bytes = input[skip..];
        using var source = MemoryMarshal.TryGetArray(bytes, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false);
        using var inflate = new DeflateStream(source, CompressionMode.Decompress);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            int read;
            while (total <= cap && (read = inflate.Read(buffer, 0, buffer.Length)) > 0)
                total += read;
        }
        catch (InvalidDataException)
        {
            // Not deflate (this way), or cut short: what inflated so far.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return total;
    }

    private sealed class Bounded(IFilter inner, BoundedPdfFilters owner) : IFilter
    {
        public IFilter Inner => inner;

        public bool IsSupported => inner.IsSupported;

        public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
        {
            var cap = CapFor(streamDictionary, owner);
            if (inner is FlateFilter && Inflated(input, cap) > cap)
                throw new PdfDecodeLimitException($"a stream inflates to more than {cap / (1024 * 1024)} MB");
            var output = inner.Decode(input, streamDictionary, filterProvider, filterIndex);
            if (output.Length > cap)
                throw new PdfDecodeLimitException($"a stream decodes to more than {cap / (1024 * 1024)} MB");
            owner.Count(output.Length);
            return output;
        }
    }
}

/// <summary>A PDF's streams are past <see cref="BoundedPdfFilters"/>' bounds; the message says which.</summary>
internal sealed class PdfDecodeLimitException(string message) : SourceReadException(message);

/// <summary>The document scan and font marking are past <see cref="BoundedPdfFilters.MaxScanWork"/>.</summary>
internal sealed class PdfScanLimitException(string message) : SourceReadException(message);
