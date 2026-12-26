using Arxtic.Application.Connectors;
using System.IO.Compression;
using System.Text;
using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// <see cref="DocumentParser"/>'s PDF bounds (R6-a finding 2): it reads page by page, stops at the page cap and once
/// the text passes the output cut (keeping what it read), and stops when cancelled, between pages. Since PdfPig can't be
/// stopped inside a page, a page that would draw more than the page budget (its content, and its forms each time
/// they're drawn) is skipped unread.
/// </summary>
public sealed class DocumentParserTests
{
    private static readonly DocumentParser Parser = new(NullLogger<DocumentParser>.Instance);

    /// <summary>A PDF of <paramref name="pages"/> pages, each with <paramref name="lines"/> lines naming the page.</summary>
    internal static byte[] Pdf(int pages, int lines = 1)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var number = 1; number <= pages; number++)
        {
            var page = builder.AddPage(PageSize.A4);
            for (var line = 0; line < lines; line++)
                page.AddText($"Page {number} line {line} of the quarterly report.", 8, new PdfPoint(20, 800 - 9 * line), font);
        }
        return builder.Build();
    }

    private static async Task<string> Parse(byte[] pdf) =>
        (await Parser.ParseAsync(new MemoryStream(pdf), "report.pdf", "application/pdf")).Text;

    /// <summary>
    /// A two-page PDF, written by hand: page 1 says "First page"; on page 2, a Flate stream of
    /// <paramref name="inflatedBytes"/> (mostly spaces, in about a thousandth of that) is either the page's content, or
    /// (<paramref name="inFont"/>) the program of the TrueType font its text uses.
    /// </summary>
    private static byte[] FlateBombPdf(int inflatedBytes, bool inFont = false, bool fontLength1 = true)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            if (!inFont)
                zlib.Write("BT /F1 12 Tf 72 712 Td (Bomb page) Tj ET\n"u8);
            var spaces = new byte[1024 * 1024];
            Array.Fill(spaces, (byte)' ');
            for (var written = 0; written < inflatedBytes; written += spaces.Length)
                zlib.Write(spaces.AsSpan(0, Math.Min(spaces.Length, inflatedBytes - written)));
        }
        var first = "BT /F1 12 Tf 72 712 Td (First page) Tj ET"u8.ToArray();
        var second = "BT /F2 12 Tf 72 712 Td (Bomb page) Tj ET"u8.ToArray();

        var output = new MemoryStream();
        void Write(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        var offsets = new List<long>();
        void Object(string dictionary, byte[]? stream = null)
        {
            offsets.Add(output.Position);
            Write($"{offsets.Count} 0 obj\n{dictionary}\n");
            if (stream is not null)
            {
                Write("stream\n");
                output.Write(stream);
                Write("\nendstream\n");
            }
            Write("endobj\n");
        }
        const string fonts = "<< /Font << /F1 7 0 R /F2 8 0 R >> >>";
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object("<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R /Resources {fonts} >>");
        Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources {fonts} >>");
        Object($"<< /Length {first.Length} >>", first);
        if (inFont)
            Object($"<< /Length {second.Length} >>", second);
        else
            Object($"<< /Length {compressed.Length} /Filter /FlateDecode >>", compressed.ToArray());
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        Object("<< /Type /Font /Subtype /TrueType /BaseFont /Bomb /FirstChar 32 /LastChar 32 /Widths [250] /FontDescriptor 9 0 R >>");
        Object("<< /Type /FontDescriptor /FontName /Bomb /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 " +
               "/Descent -200 /CapHeight 700 /StemV 80 /FontFile2 10 0 R >>");
        if (inFont)
            Object($"<< /Length {compressed.Length} {(fontLength1 ? $"/Length1 {inflatedBytes} " : "")}/Filter /FlateDecode >>", compressed.ToArray());
        else
            Object("<< /Length 0 >>", []);
        var xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    [Fact]
    public async Task AFlateContentStreamWithinThePageBudget_IsRead()
    {
        var text = await Parse(FlateBombPdf(256 * 1024));

        text.Should().Contain("First page").And.Contain("Bomb page");
    }

    [Fact]
    public void AFlateContentStreamPastThePageBudget_IsOnlyCounted_AndThePageSkipped()
    {
        var pdf = FlateBombPdf(DocumentParser.MaxPdfStreamBytes + 16 * 1024 * 1024);
        pdf.Length.Should().BeLessThan(1024 * 1024, "a thousandth of what it inflates to");

        var (text, allocated) = ParseMeasured(pdf);

        allocated.Should().BeLessThan(32L * Mib, "the stream is only counted as it inflates, up to the page budget, never kept");
        text.Should().StartWith("First page").And.NotContain("Bomb page").And.Contain("[Page 2 wasn't read");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFontProgramPastTheFontCap_IsRefused_AndThePageReadWithAStandInFont(bool withLength1)
    {
        // 16 MiB: under the 64 MiB stream cap, over the 8 MiB font cap. Without /Length1 it doesn't look like a font
        // program, but the page budget found it through the font's descriptor.
        var pdf = FlateBombPdf(16 * Mib, inFont: true, fontLength1: withLength1);

        var (text, allocated) = ParseMeasured(pdf);

        allocated.Should().BeLessThan(DocumentParser.MaxFontStreamBytes, "the font program is only counted as it inflates, never kept");
        text.Should().Be("First page\n\nBomb page");
    }

    [Fact]
    public void AFontProgramThatInflatesPastTheStreamCap_IsNeverInflatedIntoMemory()
    {
        var pdf = FlateBombPdf(DocumentParser.MaxPdfStreamBytes + 16 * 1024 * 1024, inFont: true);

        var (text, allocated) = ParseMeasured(pdf);

        allocated.Should().BeLessThan(32L * Mib, "the font program is only counted as it inflates, never kept");
        // The refusal fails the font, not the page: PdfPig reads the page with a stand-in font.
        text.Should().Be("First page\n\nBomb page");
    }

    private const int Mib = 1024 * 1024;

    /// <summary>
    /// A PDF written by hand: each page's content, Flate-compressed, and Form XObjects every page and form can draw by
    /// name (so a form can draw itself).
    /// </summary>
    private static byte[] HandPdf(IReadOnlyList<string> pages, IReadOnlyDictionary<string, string>? forms = null)
    {
        static byte[] Compressed(string content)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(Encoding.ASCII.GetBytes(content));
            return output.ToArray();
        }

        forms ??= new Dictionary<string, string>();
        var formNames = forms.Keys.ToList();
        var xObjects = string.Concat(formNames.Select((name, i) => $"/{name} {4 + i} 0 R "));
        var resources = $"<< /Font << /F1 3 0 R >> /XObject << {xObjects}>> >>";
        int PageObject(int index) => 4 + formNames.Count + 2 * index;

        var output = new MemoryStream();
        void Write(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        var offsets = new List<long>();
        void Object(string dictionary, byte[]? stream = null)
        {
            offsets.Add(output.Position);
            Write($"{offsets.Count} 0 obj\n{dictionary}\n");
            if (stream is not null)
            {
                Write("stream\n");
                output.Write(stream);
                Write("\nendstream\n");
            }
            Write("endobj\n");
        }
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object($"<< /Type /Pages /Kids [{string.Join(" ", pages.Select((_, i) => $"{PageObject(i)} 0 R"))}] /Count {pages.Count} >>");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        foreach (var name in formNames)
        {
            var content = Compressed(forms[name]);
            Object($"<< /Type /XObject /Subtype /Form /BBox [0 0 612 792] /Resources {resources} /Length {content.Length} /Filter /FlateDecode >>", content);
        }
        for (var i = 0; i < pages.Count; i++)
        {
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {PageObject(i) + 1} 0 R /Resources {resources} >>");
            var content = Compressed(pages[i]);
            Object($"<< /Length {content.Length} /Filter /FlateDecode >>", content);
        }
        var xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static string Text(string words) => $"BT /F1 12 Tf 72 712 Td ({words}) Tj ET\n";

    /// <summary>About <paramref name="bytes"/> of drawing instructions, nearly all letters.</summary>
    private static string Letters(int bytes)
    {
        var builder = new StringBuilder("BT /F1 8 Tf 20 800 Td\n", bytes + 256);
        var line = $"({new string('a', 120)}) Tj 0 -9 Td\n";
        while (builder.Length < bytes)
            builder.Append(line);
        return builder.Append("ET\n").ToString();
    }

    /// <summary>The text, and what reading it allocated on this thread, after a first read that loads PdfPig's own tables.</summary>
    private static (string Text, long Allocated) ParseMeasured(byte[] pdf)
    {
        DocumentParser.ParsePdf(new MemoryStream(HandPdf([Text("Warm up")])), default);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var text = DocumentParser.ParsePdf(new MemoryStream(pdf), default);
        return (text, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void APageOfMebibytesOfLetters_IsSkippedUnread_WithinAModestBudget_AndTheOtherPagesAreRead()
    {
        // Read, this page would take PdfPig about 1.8 GB and seconds; it's a few kilobytes compressed.
        var pdf = HandPdf([Text("First page"), Letters(4 * Mib), Text("Third page")]);
        pdf.Length.Should().BeLessThan(Mib);

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().Contain("First page").And.Contain("Third page").And.NotContain("aaaa")
            .And.Contain($"[Page 2 wasn't read: it draws more than {DocumentParser.MaxPageContentBytes / 1024} KB of content.]");
        allocated.Should().BeLessThan(32L * Mib, "the page is measured, not read");
    }

    [Fact]
    public void AFormDrawnOverAndOver_CountsEachTimeItsDrawn()
    {
        var pdf = HandPdf([string.Concat(Enumerable.Repeat("/Fm Do\n", 3000)), Text("Second page")],
            new Dictionary<string, string> { ["Fm"] = Text(new string('b', 100)) });

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read").And.Contain("Second page").And.NotContain("bbbb");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Fact]
    public void FormsNestedFanningOut_OrDrawingThemselves_AreSkipped()
    {
        var forms = new Dictionary<string, string>
        {
            // A page that draws A once draws C 2,500 times.
            ["A"] = string.Concat(Enumerable.Repeat("/B Do\n", 50)),
            ["B"] = string.Concat(Enumerable.Repeat("/C Do\n", 50)),
            ["C"] = Text(new string('c', 100)),
            ["Self"] = "/Self Do\n"
        };
        var pdf = HandPdf(["/A Do\n", "/Self Do\n", Text("Third page")], forms);

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().Contain("[Page 1 wasn't read").And.Contain("[Page 2 wasn't read").And.Contain("Third page").And.NotContain("cccc");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Fact]
    public void AFormDrawnAFewTimes_IsRead()
    {
        var pdf = HandPdf(["/Logo Do\n/Logo Do\n" + Text("Page text")], new Dictionary<string, string> { ["Logo"] = Text("Company logo") });

        var (text, _) = ParseMeasured(pdf);

        text.Should().Contain("Page text").And.Contain("Company logo").And.NotContain("wasn't read");
    }

    [Theory]
    [InlineData("/Fm1 Do", new[] { "Fm1" })]
    [InlineData("/Fm1 0Do", new[] { "Fm1" })]
    [InlineData("BI /W 1 /H 1 /BPC 8ID ( EI\n/Fm1 Do /Fm1 Do % )", new[] { "Fm1", "Fm1" })]
    [InlineData("/Fm1 %note\nDo", new[] { "Fm1" })]
    [InlineData("/A /B Do", new[] { "A" })]
    [InlineData("(Do it) Tj <446f> Tj", new string[0])]
    [InlineData("/Im#20x Do", new[] { "Im x" })]
    public void ThePageBudget_SeesEachDo_AsPdfPigParsesIt(string content, string[] names)
    {
        PdfPageBudget.DrawnNames(Encoding.Latin1.GetBytes(content)).Should().Equal(names);
    }

    [Theory]
    [InlineData("control", "{0}")]
    [InlineData("a number glued to Do", "{0}")]
    [InlineData("an inline image glued to ID, hiding a string", "BI /W 1 /H 1 /BPC 8ID ( EI\n{0}% )\n")]
    public void HiddenDraws_AreCounted(string kind, string wrapper)
    {
        // R6-a's second re-check: 80 draws of an 8 KiB form, which a lexer of our own missed.
        var draw = kind == "a number glued to Do" ? "/Fm1 0Do\n" : "/Fm1 Do\n";
        var page = string.Format(System.Globalization.CultureInfo.InvariantCulture, wrapper, string.Concat(Enumerable.Repeat(draw, 80)));
        var pdf = HandPdf([page, Text("Second page")], new Dictionary<string, string> { ["Fm1"] = Letters(8 * 1024) });

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read").And.Contain("Second page").And.NotContain("aaaa");
        allocated.Should().BeLessThan(32L * Mib);
    }

    /// <summary>Whether <see cref="PdfPageBudget"/> lets page 1 of <paramref name="pdf"/> be read, as ParsePdf asks it.</summary>
    private static bool Fits(byte[] pdf)
    {
        var filters = new BoundedPdfFilters();
        var options = new UglyToad.PdfPig.ParsingOptions { FilterProvider = filters };
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf, options);
        document.AddPageFactory(new PdfPageContent.Factory());
        return new PdfPageBudget(document, filters, options).Fits(document.GetPage<PdfPageContent>(1));
    }

    [Fact]
    public void GluedOperatorsNumbersAndInlineImages_NeverHideADrawFromTheBudget()
    {
        // Random content made of operators, numbers, names, strings, comments and inline images, mostly with no space
        // between them. With a 1-letter form, PdfPig's text shows how many times it really drew the form; with a 200 KiB
        // one, the budget must refuse the page whenever those draws are past it.
        string[] draws = ["/Fm1 Do", "/Fm1 0Do", "/Fm1", "Do", "0Do", "/Fm1\nDo", "/Fm1%c\nDo"];
        string[] pieces =
        [
            "0", "8", "-1", ".5", "8ID", "ID", "EI", "BI /W 1 /H 1 /BPC 8", "(", ")", "%", "\n", "\r",
            " ", "q", "Q", "<", ">", "[", "]", "<<", ">>", "\\", "Tj", "BT", "ET", "true", "null"
        ];
        var random = new Random(20261209);
        var compared = 0;
        var heavy = 0;
        for (var round = 0; round < 400; round++)
        {
            var content = string.Concat(Enumerable.Range(0, random.Next(20, 160))
                .Select(_ => random.Next(10) < 4 ? draws[random.Next(draws.Length)] : pieces[random.Next(pieces.Length)]));
            int drawn;
            try
            {
                // PdfPig itself, without the budget: how many times it draws the form.
                using var cheap = UglyToad.PdfPig.PdfDocument.Open(HandPdf([content], new Dictionary<string, string> { ["Fm1"] = "BT /F1 1 Tf (b) Tj ET" }));
                drawn = cheap.GetPage(1).Text.Count(c => c == 'b');
            }
            catch (Exception)
            {
                continue; // PdfPig refused the page: nothing to compare.
            }
            compared++;

            try
            {
                PdfPageBudget.DrawnNames(Encoding.Latin1.GetBytes(content + "\n")).Count(n => n == "Fm1")
                    .Should().BeGreaterThanOrEqualTo(drawn, content);
            }
            catch (PdfPageBudget.Unmeasurable)
            {
                // Content the budget can't parse is never read.
            }
            var expensive = HandPdf([content], new Dictionary<string, string> { ["Fm1"] = Letters(200 * 1024) });
            if (drawn * (200L * 1024) > DocumentParser.MaxPageContentBytes)
            {
                heavy++;
                Fits(expensive).Should().BeFalse(content);
            }
        }

        compared.Should().BeGreaterThan(100, "most rounds are pages PdfPig reads");
        heavy.Should().BeGreaterThan(20, "enough of them draw the form past the budget");
    }

    /// <summary>
    /// A PDF of the given objects, numbered from 1 (the first must be the catalog); a stream is
    /// <c>(dictionary entries, content)</c>, its content Flate-compressed (with <c>/Filter /FlateDecode</c> unless the
    /// entries name the filter), or <c>(entries, content, false)</c>, unfiltered.
    /// </summary>
    private static byte[] RawPdf(params object[] objects)
    {
        var output = new MemoryStream();
        void Write(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        var offsets = new List<long>();
        Write("%PDF-1.4\n");
        foreach (var body in objects)
        {
            offsets.Add(output.Position);
            Write($"{offsets.Count} 0 obj\n");
            if (body is (string raw, string unfiltered, false))
            {
                var bytes = Encoding.Latin1.GetBytes(unfiltered);
                Write($"<< {raw} /Length {bytes.Length} >>\nstream\n");
                output.Write(bytes);
                Write("\nendstream\n");
            }
            else if (body is (string entries, string content))
            {
                using var compressed = new MemoryStream();
                using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                    zlib.Write(Encoding.ASCII.GetBytes(content));
                // Entries that name the filter themselves (/F, an indirect /Filter) keep theirs.
                var filter = entries.Contains("/F ") || entries.Contains("/Filter ") ? "" : " /Filter /FlateDecode";
                Write($"<< {entries} /Length {compressed.Length}{filter} >>\nstream\n");
                output.Write(compressed.ToArray());
                Write("\nendstream\n");
            }
            else
            {
                Write($"{body}\n");
            }
            Write("endobj\n");
        }
        var xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    [Fact]
    public void AFormDrawnWithACommentBeforeItsDo_StillCounts()
    {
        var pdf = HandPdf([string.Concat(Enumerable.Repeat("/Fm %drawn\nDo\n", 3000)), Text("Second page")],
            new Dictionary<string, string> { ["Fm"] = Text(new string('b', 100)) });

        var (text, _) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read").And.Contain("Second page");
    }

    [Fact]
    public void ContentsBehindAChainOfReferences_AreUnmeasurable_SoNotRead()
    {
        // The page's /Contents is object 4, which is a reference to 5, ... to 14, which is 4 MiB of letters.
        var chain = Enumerable.Range(5, 10).Select(n => (object)$"{n} 0 R");
        var pdf = RawPdf([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 16 0 R >> >> >>",
            .. chain,
            ("", Letters(4 * Mib)),
            "<< >>",
            Helvetica]);

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read").And.NotContain("aaaa");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Fact]
    public void ANameDefinedTwice_CountsTheCostliestForm()
    {
        // The page's own /Fm is small, and the one it could inherit is 2 MiB of letters.
        var pdf = RawPdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 7 0 R >> /XObject << /Fm 5 0 R >> >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 7 0 R >> /XObject << /Fm 6 0 R >> >> >>",
            ("", "/Fm Do\n"),
            ("/Type /XObject /Subtype /Form /BBox [0 0 612 792]", Letters(2 * Mib)),
            ("/Type /XObject /Subtype /Form /BBox [0 0 612 792]", Text("Small form")),
            Helvetica);

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(2 * Mib, false)]
    public void AType3FontsGlyphProcedures_CountOnce(int procedureBytes, bool read)
    {
        var procedure = "1000 0 d0\n" + string.Concat(Enumerable.Repeat("0 0 m 100 100 l 200 0 l h f\n", procedureBytes / 28 + 1));
        var pdf = RawPdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /T3 5 0 R >> >> >>",
            ("", "BT /T3 12 Tf 20 700 Td (aaa) Tj ET\n"),
            "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> " +
            "/Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] /Resources << >> >>",
            ("", procedure));

        var (text, _) = ParseMeasured(pdf);

        if (read)
            text.Should().Contain("aaa").And.NotContain("wasn't read");
        else
            text.Should().StartWith("[Page 1 wasn't read");
    }

    [Fact]
    public async Task APdf_IsReadPageByPage()
    {
        var text = await Parse(Pdf(3));

        text.Should().Contain("Page 1 line 0").And.Contain("Page 3 line 0").And.NotContain("truncated");
    }

    [Fact]
    public async Task PastThePageCap_TheRestIsCut_WithAMarker()
    {
        var text = await Parse(Pdf(DocumentParser.MaxPdfPages + 20));

        text.Should().Contain($"Page {DocumentParser.MaxPdfPages} line 0").And.NotContain($"Page {DocumentParser.MaxPdfPages + 1} line 0");
        text.Should().EndWith($"[... document truncated after {DocumentParser.MaxPdfPages} pages ...]");
    }

    [Fact]
    public async Task PastTheOutputCut_ItStopsReading_AndTheTextIsCutAsBefore()
    {
        // About 4,500 characters a page: the cut comes near page 23 of 200, and the pages after it aren't read.
        var text = await Parse(Pdf(200, lines: 80));

        const string marker = "\n\n[... document truncated at 100,000 characters ...]";
        text.Should().HaveLength(DocumentParser.MaxOutputChars + marker.Length).And.EndWith(marker);
        text.Should().StartWith("Page 1 line 0");
    }

    [Fact]
    public async Task ACancelledToken_StopsTheReading()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => Parser.ParseAsync(new MemoryStream(Pdf(5)), "report.pdf", "application/pdf", cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ATokenCancelledWhileReading_StopsItBetweenPages()
    {
        var pdf = Pdf(DocumentParser.MaxPdfPages, lines: 40);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        // Synchronous, as PdfPig is: the token is checked before each page, so the reading ends long before page 500.
        var act = () => DocumentParser.ParsePdf(new MemoryStream(pdf), cancel.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    // ---- R6-a's third re-check: every decision the measure makes is PdfPig's own ----

    private const string Pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
    private const string Catalog = "<< /Type /Catalog /Pages 2 0 R >>";

    private static string Draws(string draw, int count) => string.Concat(Enumerable.Repeat(draw, count));

    [Theory]
    [InlineData("/F /FlateDecode")]
    [InlineData("/Filter 7 0 R")]
    [InlineData("/F [/FlateDecode]")]
    public void ContentWhoseFilterIsNamedAnyWayPdfPigTakes_IsDecodedAsPdfPigDecodesIt(string filterEntry)
    {
        // 80 draws of an 8 KiB form, behind a filter named the way the measure once didn't read (/F), or indirectly.
        var pdf = RawPdf(
            Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 6 0 R >> /XObject << /Fm1 5 0 R >> >> >>",
            (filterEntry, Draws("/Fm1 Do\n", 80)),
            ("/Type /XObject /Subtype /Form /BBox [0 0 612 792] /Resources << /Font << /F1 6 0 R >> >>", Letters(8 * 1024), false),
            Helvetica,
            "/FlateDecode");

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read").And.NotContain("aaaa");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Theory]
    [InlineData("/Im1 Do\n", "/XObject << /Im1 5 0 R >>",
        "/Type /XObject /Subtype /Image /Width 256 /Height 256 /ColorSpace /DeviceGray /BitsPerComponent 8")]
    [InlineData("/GS1 gs\n", "/ExtGState << /GS1 << /SMask << /Type /Mask /S /Luminosity /G 5 0 R >> >> >>",
        "/Type /XObject /Subtype /Form /BBox [0 0 612 792] /Group << /S /Transparency /CS /DeviceGray >>")]
    public void AnImageDrawnOrASoftMaskSet_OverAndOver_CountsItsBytesEachTime(string operation, string resource, string entries)
    {
        // PdfPig copies the image's (or the soft mask's) 64 KiB on every Do (or gs): 5,000 of them would be 320 MB.
        var pdf = RawPdf(
            Catalog, Pages,
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 6 0 R >> {resource} >> >>",
            ("", Draws(operation, 5000) + Text("Page text")),
            (entries, new string('A', 64 * 1024), false),
            Helvetica);

        var (text, allocated) = ParseMeasured(pdf);

        text.Should().StartWith("[Page 1 wasn't read");
        allocated.Should().BeLessThan(32L * Mib);
    }

    [Fact]
    public void AnImageDrawnAFewTimes_IsRead()
    {
        var pdf = RawPdf(
            Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 6 0 R >> /XObject << /Im1 5 0 R >> >> >>",
            ("", "q 100 0 0 100 0 0 cm /Im1 Do Q\n" + Text("Page text")),
            ("/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceGray /BitsPerComponent 8", new string('A', 256), false),
            Helvetica);

        ParseMeasured(pdf).Text.Should().Be("Page text");
    }

    [Fact]
    public void AFontReachedOnlyThroughAGraphicsState_IsCappedAsAFont()
    {
        // The font isn't in the page's /Font resources, only in an ExtGState's /Font, and its program has none of a font
        // program's own keys: only being found as a font gives it the font cap.
        var pdf = RawPdf(
            Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /ExtGState << /GS1 << /Font [5 0 R 12] >> >> >> >>",
            ("", "BT /GS1 gs 72 712 Td (Bomb page) Tj ET\n"),
            "<< /Type /Font /Subtype /TrueType /BaseFont /Bomb /FirstChar 32 /LastChar 32 /Widths [250] /FontDescriptor 6 0 R >>",
            "<< /Type /FontDescriptor /FontName /Bomb /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 " +
            "/CapHeight 700 /StemV 80 /FontFile2 7 0 R >>",
            ("", new string(' ', 16 * Mib)));
        var filters = new BoundedPdfFilters();
        using (var document = UglyToad.PdfPig.PdfDocument.Open(pdf, new UglyToad.PdfPig.ParsingOptions { FilterProvider = filters }))
        {
            PdfStreamScan.Refusal(document, filters).Should().BeNull();
            var program = ((UglyToad.PdfPig.Tokens.StreamToken)document.Structure.GetObject(new UglyToad.PdfPig.Core.IndirectReference(7, 0)).Data).StreamDictionary;
            BoundedPdfFilters.CapFor(program, filters).Should().Be(DocumentParser.MaxFontStreamBytes);
        }

        var (_, allocated) = ParseMeasured(pdf);

        allocated.Should().BeLessThan(DocumentParser.MaxFontStreamBytes, "the 16 MiB program is only counted as it inflates");
    }

    [Fact]
    public void AnUnfilteredPostScriptFunctionPastItsCap_RefusesThePdf()
    {
        // PdfPig parses a calculator function at about 130 bytes a byte; one with no filter never meets the filter cap.
        var function = "{ " + Draws("1 add 1 sub ", (DocumentParser.MaxPostScriptFunctionBytes / 12) + 100) + "}";
        var pdf = RawPdf(
            Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 6 0 R >> /Shading << /Sh1 5 0 R >> >> >>",
            ("", "/Sh1 sh\n" + Text("Page text")),
            "<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function 7 0 R >>",
            Helvetica,
            ("/FunctionType 4 /Domain [0 1] /Range [0 1]", function, false));

        var act = () => DocumentParser.ParsePdf(new MemoryStream(pdf), default);

        act.Should().Throw<SourceReadException>().WithMessage("PDF isn't read: it holds a font, character map or function of more than 64 KB.");
    }

    [Fact]
    public void AFilteredPostScriptFunctionPastItsCap_IsNeverParsed()
    {
        var function = "{ " + Draws("1 add 1 sub ", 4 * Mib / 12) + "}";
        var pdf = RawPdf(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 6 0 R >> >> >>",
            ("", Text("First page")),
            "<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function 7 0 R >>",
            Helvetica,
            ("/FunctionType 4 /Domain [0 1] /Range [0 1]", function),
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 9 0 R /Resources << /Font << /F1 6 0 R >> /Shading << /Sh1 5 0 R >> >> >>",
            ("", "/Sh1 sh\n" + Text("Second page")));

        var (text, allocated) = ParseMeasured(pdf);

        allocated.Should().BeLessThan(32L * Mib, "4 MiB of calculator function would take PdfPig about 500 MB to parse");
        text.Should().StartWith("First page");
    }

    // ---- R6-a's final re-check: the document scan's own work is bounded ----

    [Fact]
    public void FontsNamingEachOtherOverAndOver_AreMarkedOnceEach_AndTheScanFinishesQuickly()
    {
        // Six Type0 fonts, each naming the next as its descendant 2,000 times: followed every time, that's 2,000^4 visits
        // (about 10^13); followed once each, a few thousand.
        const int levels = 6, fanOut = 2000;
        var chain = Enumerable.Range(0, levels).Select(level => (object)(level == levels - 1
            ? "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Chain >>"
            : $"<< /Type /Font /Subtype /Type0 /BaseFont /Chain /Encoding /Identity-H /DescendantFonts [{Draws($"{7 + level} 0 R ", fanOut)}] >>"));
        var pdf = RawPdf([
            Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            ("", Text("Page text")),
            Helvetica,
            .. chain]);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var text = DocumentParser.ParsePdf(new MemoryStream(pdf), default);

        text.Should().Be("Page text");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void PastItsWorkBudget_TheScanRefusesTheDocument()
    {
        var filters = new BoundedPdfFilters(maxScanWork: 20);
        using var document = UglyToad.PdfPig.PdfDocument.Open(HandPdf([Text("One"), Text("Two"), Text("Three")]),
            new UglyToad.PdfPig.ParsingOptions { FilterProvider = filters });

        PdfStreamScan.Refusal(document, filters).Should().Be("looking through it takes more than 20 steps");
        new BoundedPdfFilters().Invoking(f =>
        {
            using var again = UglyToad.PdfPig.PdfDocument.Open(HandPdf([Text("One")]), new UglyToad.PdfPig.ParsingOptions { FilterProvider = f });
            PdfStreamScan.Refusal(again, f).Should().BeNull();
        }).Should().NotThrow();
    }

    [Fact]
    public async Task TheScansWork_ChecksTheParsesCancellation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var filters = new BoundedPdfFilters { Cancellation = cancel.Token };

        filters.Invoking(f =>
        {
            for (var i = 0; i < 2048; i++)
                f.Work();
        }).Should().Throw<OperationCanceledException>();
        // Before the scan's first object, as at every 1,024 steps of it.
        var tokens = new BoundedPdfFilters();
        using var document = UglyToad.PdfPig.PdfDocument.Open(HandPdf([Text("One")]), new UglyToad.PdfPig.ParsingOptions { FilterProvider = tokens });
        var scan = () => PdfStreamScan.Refusal(document, tokens, cancel.Token);
        scan.Should().Throw<OperationCanceledException>();
        await Parser.Invoking(p => p.ParseAsync(new MemoryStream(HandPdf([Text("One")])), "report.pdf", "application/pdf", cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Sources:Pdf: reading in a child process with a hard heap limit ----

    private static PdfTextExtractor Extractor(PdfIsolation isolation = PdfIsolation.Process, long? maxMemoryBytes = null, TimeSpan? timeout = null)
    {
        var options = new SourcesOptions();
        options.Pdf.Isolation = isolation;
        if (maxMemoryBytes is { } memory)
            options.Pdf.MaxMemoryBytes = memory;
        if (timeout is { } limit)
            options.Pdf.ExtractTimeout = limit;
        return new PdfTextExtractor(Options.Create(options), NullLogger<PdfTextExtractor>.Instance);
    }

    [Fact]
    public async Task AChildProcess_ReadsAPdfAsTheServerWould()
    {
        var pdf = Pdf(3, lines: 2);

        var text = await Extractor().ExtractAsync(pdf, default);

        text.Should().Be(DocumentParser.ParsePdf(new MemoryStream(pdf), default));
        text.Should().Contain("Page 3 line 1");
    }

    [Fact]
    public async Task AChildProcess_SaysWhyAPdfIsntRead()
    {
        var act = () => Extractor().ExtractAsync(HandPdf(["q 0 0 1 rg Q\n"]), default);

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("PDF contains no extractable text*");
    }

    [Fact]
    public async Task AChildProcess_RefusesAPdfThatNeedsMoreThanItsHeap()
    {
        // A page just under the drawing cap takes PdfPig about 200 MB to read: past a 64 MiB heap.
        var pdf = HandPdf([Letters(DocumentParser.MaxPageContentBytes - 16 * 1024)]);

        var act = () => Extractor(maxMemoryBytes: PdfSourceOptions.MinMemoryBytes).ExtractAsync(pdf, default);

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("*needs more memory to read than this server allows*");
        (await Extractor().ExtractAsync(pdf, default)).Should().Contain("aaaa", "the default heap holds it");
    }

    [Fact]
    public async Task AChildProcess_IsKilledPastTheTimeout()
    {
        var act = () => Extractor(timeout: TimeSpan.FromMilliseconds(1)).ExtractAsync(Pdf(1), default);

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("PDF isn't read: reading it took more than*");
    }

    [Fact]
    public async Task TheParser_ReadsPdfsThroughTheExtractor_AndStillCutsTheText()
    {
        var parser = new DocumentParser(NullLogger<DocumentParser>.Instance, Extractor());

        var result = await parser.ParseAsync(new MemoryStream(Pdf(400, lines: 40)), "report.pdf", "application/pdf");

        result.Text.Should().EndWith("[... document truncated at 100,000 characters ...]");
        result.Text.Length.Should().BeLessThan(DocumentParser.MaxOutputChars + 100);
    }

    [Fact]
    public void TheChild_GetsNoneOfTheServersSettingsOrSecrets()
    {
        var server = new System.Collections.Hashtable
        {
            ["PATH"] = "/usr/bin",
            ["DOTNET_ROOT"] = "/usr/share/dotnet",
            ["ConnectionStrings__DefaultConnection"] = "Host=db;Password=secret",
            ["App__SigningSecret"] = "secret",
            ["AI__ApiKey"] = "secret",
        };

        var environment = PdfTextExtractor.ChildEnvironment(server, 512L * 1024 * 1024);

        environment.Keys.Should().BeEquivalentTo(
            "PATH", "DOTNET_ROOT", "DOTNET_GCHeapHardLimit", "DOTNET_gcServer", "DOTNET_GCgen0size", "DOTNET_EnableDiagnostics",
            "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO");
        environment["DOTNET_GCHeapHardLimit"].Should().Be("0x20000000");
    }

    [Fact]
    public async Task WithoutIsolation_ThePdfIsReadInThisProcess()
    {
        (await Extractor(PdfIsolation.None).ExtractAsync(Pdf(1), default)).Should().Contain("Page 1 line 0");
    }
}
