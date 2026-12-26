using Arxtic.Application.Connectors;
using System.Diagnostics;
using System.Text;
using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// Hostile pages fail fast and cleanly: too deep, too many elements, or too slow. Before these limits, 1,500 nested
/// divs took a minute of CPU and 100,000 overflowed the stack (an uncatchable crash).
/// </summary>
public class WebPageLimitsTests
{
    private static readonly Uri PageUri = new("https://www.example.com/page");
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(5);

    private static Task<string> ExtractAsync(string html, WebPageLimits? limits = null, CancellationToken ct = default) =>
        WebPageExtractor.ExtractAsync(html, PageUri, null, limits ?? WebPageLimits.Default, ct);

    private static string Nested(int depth, bool closed = true) =>
        "<html><body>" + string.Concat(Enumerable.Repeat("<div>", depth)) + "<p>Deep text.</p>" +
        (closed ? string.Concat(Enumerable.Repeat("</div>", depth)) : "") + "</body></html>";

    [Fact]
    public async Task AGeneratedTwoMegabytePage_WithTooManyElements_FailsFast()
    {
        var html = new StringBuilder("<html><body><article>");
        while (html.Length < 2 * 1024 * 1024)
            html.Append("<span>w</span>");
        html.Append("</article></body></html>");
        var stopwatch = Stopwatch.StartNew();

        var act = () => ExtractAsync(html.ToString());

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("The page has more than 100,000 elements*");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
    }

    [Theory]
    [InlineData(10_000, true)]
    [InlineData(100_000, false)]
    [InlineData(600, true)]
    public async Task AVeryDeepPage_FailsFast_WithoutCrashing(int depth, bool closed)
    {
        var stopwatch = Stopwatch.StartNew();

        var act = () => ExtractAsync(Nested(depth, closed));

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("The page nests elements more than 512 levels deep*");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
    }

    /// <summary>
    /// It checks that the depth and element limits let the page through, not how fast a busy machine reads it: the
    /// default 15 s extraction deadline was missed under heavy load, so the deadline here is generous. The
    /// default memory budgets still apply.
    /// </summary>
    [Fact]
    public async Task ADeepButAllowedPage_IsRead()
    {
        var text = await ExtractAsync(Nested(300), WebPageLimits.Default with { Timeout = TimeSpan.FromMinutes(5) });

        text.Should().Contain("Deep text.");
    }

    [Fact]
    public async Task TheLimitsAreSettings()
    {
        var limits = new WebPageLimits(MaxDepth: 40, MaxElements: 1000, Timeout: TimeSpan.FromSeconds(15));

        await FluentActions.Invoking(() => ExtractAsync(Nested(50), limits)).Should().ThrowAsync<SourceReadException>()
            .WithMessage("*40 levels*");
        var wide = "<html><body>" + string.Concat(Enumerable.Repeat("<p>x</p>", 1200)) + "</body></html>";
        await FluentActions.Invoking(() => ExtractAsync(wide, limits)).Should().ThrowAsync<SourceReadException>()
            .WithMessage("*1,000 elements*");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(600)]
    public void ReadabilityReparses_EnforceTheConfiguredDepth(int divs)
    {
        // html, body, divs and p. Include a depth above the parser's normal flattening threshold.
        var html = Nested(divs);
        var limits = WebPageLimits.Default with { MaxDepth = divs + 3 };
        using var document = WebPageExtractor.ParseReadabilityHtml(html, limits);
        document.Body!.TextContent.Should().Contain("Deep text.");

        Action deeper = () => WebPageExtractor.ParseReadabilityHtml(html, limits with { MaxDepth = divs + 2 }).Dispose();
        deeper.Should().Throw<SourceReadException>().WithMessage($"*{divs + 2} levels*");
    }

    [Fact]
    public void TheConfiguredDepth_IsEnforcedPastTheParsersDefault()
    {
        // html, body, 600 divs and p. AngleSharp would normally flatten the deepest elements.
        var html = Nested(600);
        var limits = WebPageLimits.Default with { MaxDepth = 603 };
        WebPageExtractor.Extract(html, PageUri, "p", limits).Should().Contain("Deep text.");

        var act = () => WebPageExtractor.Extract(html, PageUri, "p", limits with { MaxDepth = 602 });
        act.Should().Throw<SourceReadException>().WithMessage("*602 levels*");
    }

    /// <summary>
    /// Formatting elements left open inside a closed block are re-created by the parser in every later block:
    /// this 238 KB page would build 8 million elements (1.7 GB in a container before).
    /// </summary>
    private static string Amplifying(int formatting, int blocks) =>
        "<html><body><div>" + string.Concat(Enumerable.Range(0, formatting).Select(i => $"<b id=b{i}>")) + "</div>" +
        string.Concat(Enumerable.Repeat("<div>x</div>", blocks)) + "</body></html>";

    [Theory]
    [InlineData(400, "more than 100 formatting elements open")]
    [InlineData(90, "more than 100,000 elements")]
    public void FormattingElementAmplification_IsRefusedBeforeParsing_WithLittleMemory(int formatting, string error)
    {
        var html = Amplifying(formatting, 20_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.Extract(html, PageUri, null);

        act.Should().Throw<SourceReadException>().WithMessage($"*{error}*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(20 * 1024 * 1024);
        stopwatch.Elapsed.Should().BeLessThan(Fast);
    }

    private static string Bolds(int n) => string.Concat(Enumerable.Range(0, n).Select(i => $"<b id=b{i}>"));

    private static string Blocks => string.Concat(Enumerable.Repeat("<div>x</div>", 20_000));

    /// <summary>Inside a table cell the parser ignores </b>, so the bolds stay active while the prescan sees them closed.</summary>
    private static string IgnoredEndTagsInACell =>
        "<html><body><div>" + Bolds(90) + "<table><tr><td>" + string.Concat(Enumerable.Repeat("</b>", 90)) +
        "</td></tr></table></div>" + Blocks + "</body></html>";

    [Fact]
    public void IgnoredEndTagsInATableCell_AreStoppedByTheParseMemoryBudget()
    {
        var html = IgnoredEndTagsInACell;
        var limits = WebPageLimits.Default with { MaxParseAllocationBytes = 16 * 1024 * 1024 };
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.Extract(html, PageUri, null, limits);

        act.Should().Throw<SourceReadException>().WithMessage("Reading the page takes more than 16 MB of memory*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(20 * 1024 * 1024);
        stopwatch.Elapsed.Should().BeLessThan(Fast);
    }

    [Fact]
    public void IgnoredEndTagsInATableCell_StayWithinTheDefaultBudget()
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        var act = () => WebPageExtractor.Extract(IgnoredEndTagsInACell, PageUri, null);

        act.Should().Throw<SourceReadException>().WithMessage("Reading the page takes more than 80 MB of memory*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(WebPageLimits.DefaultMaxParseAllocationBytes + 8 * 1024 * 1024);
    }

    [Theory]
    [InlineData("svg", "style")]
    [InlineData("svg", "title")]
    [InlineData("math", "style")]
    public void SvgAndMathMLText_IsNotSkippedAsRawText(string root, string element)
    {
        var html = $"<html><body><{root}><{element}><div>" + Bolds(400) + "</div>" + Blocks + "</body></html>";
        var before = GC.GetAllocatedBytesForCurrentThread();

        var act = () => WebPageExtractor.Extract(html, PageUri, null);

        act.Should().Throw<SourceReadException>().WithMessage("*more than 100 formatting elements open*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(20 * 1024 * 1024);
        WebPageExtractor.Prescan($"<{root}><{element}><b><i>").OpenFormatting.Should().Be(2);
        WebPageExtractor.Prescan($"<{element}><b><i></{element}>").OpenFormatting.Should().Be(0, "outside SVG it is raw text");
    }

    [Fact]
    public async Task Extractions_WaitForAFreeSlot_AndReleaseItWhenTheThreadEnds()
    {
        using var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        using var waiting = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var blocked = () => WebPageExtractor.ExtractAsync(Nested(5), PageUri, null, WebPageLimits.Default, waiting.Token, gate);
        await blocked.Should().ThrowAsync<OperationCanceledException>("the only slot is taken");

        gate.Release();
        var slow = "<html><body><article>" + string.Concat(Enumerable.Range(0, 50_000).Select(i => $"<p>Paragraph {i}.</p>")) + "</article></body></html>";
        var timedOut = () => WebPageExtractor.ExtractAsync(slow, PageUri, null, WebPageLimits.Default with { Timeout = TimeSpan.FromMilliseconds(100) },
            CancellationToken.None, gate);
        await timedOut.Should().ThrowAsync<SourceReadException>();
        (await gate.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the slot comes back once the stopped extraction ends");
        gate.Release();

        (await WebPageExtractor.ExtractAsync(Nested(5), PageUri, null, WebPageLimits.Default, CancellationToken.None, gate)).Should().Contain("Deep text.");
        gate.CurrentCount.Should().Be(1);
    }

    /// <summary>
    /// AngleSharp matches descendant combinators by backtracking, about tenfold per combinator: on 60 nested divs,
    /// "section" and five "div"s took 1.2 s and six took 11.8 s, holding the extraction slot and a core all along.
    /// </summary>
    [Fact]
    public async Task ASelectorWithManyDescendantCombinators_IsRefused_AndTheSlotIsFree()
    {
        using var gate = new SemaphoreSlim(1, 1);
        const string selector = "section div div div div div div div div div div";
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.ExtractAsync(Nested(60), PageUri, selector, WebPageLimits.Default, CancellationToken.None, gate);

        (await act.Should().ThrowAsync<SourceReadException>())
            .WithMessage("The CSS selector can have at most 3 descendant (space) or ~ combinators*");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
        gate.CurrentCount.Should().Be(1);
    }

    /// <summary>Three descendant combinators took AngleSharp over 20 s at the depth limit; matching here is linear.</summary>
    [Theory]
    [InlineData("section div div div", "deep")]
    [InlineData("section ~ p ~ p ~ p", "wide")]
    public async Task ASelectorAtTheCap_OnAPageAtTheLimits_FinishesQuickly_AndReleasesTheSlot(string selector, string shape)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var html = shape == "deep"
            ? Nested(500)
            : "<html><body>" + string.Concat(Enumerable.Repeat("<p>Wide text.</p>", 20_000)) + "</body></html>";
        var stopwatch = Stopwatch.StartNew();

        var missing = () => WebPageExtractor.ExtractAsync(html, PageUri, selector, WebPageLimits.Default, CancellationToken.None, gate);

        (await missing.Should().ThrowAsync<SourceReadException>()).WithMessage("*matched nothing on the page.");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
        gate.CurrentCount.Should().Be(1);
        var found = await WebPageExtractor.ExtractAsync(html, PageUri, shape == "deep" ? "body div div p" : "p ~ p ~ p ~ p:last-child",
            WebPageLimits.Default, CancellationToken.None, gate);
        found.Should().Contain(shape == "deep" ? "Deep text." : "Wide text.");
        gate.CurrentCount.Should().Be(1);
    }

    /// <summary>
    /// The worst a selector in the grammar can do: three ~ steps, each counting siblings four ways, on 20,000 siblings
    /// is many seconds of matching. The checkpoint runs on elapsed time too, so it stops at the timeout, and the slot
    /// is free right after.
    /// </summary>
    [Fact]
    public async Task TheWorstAllowedSelector_IsStoppedAtTheTimeout_AndFreesTheSlot()
    {
        const string step = "p:nth-child(n):nth-last-child(n):nth-of-type(n):nth-last-of-type(n)";
        const string selector = $"section ~ {step} ~ {step} ~ {step}";
        WebPageExtractor.ValidateSelector(selector).Should().BeNull("it is within the limits");
        using var gate = new SemaphoreSlim(1, 1);
        var html = "<html><body>" + string.Concat(Enumerable.Repeat("<p>Wide text.</p>", 20_000)) + "</body></html>";
        var limits = WebPageLimits.Default with { Timeout = TimeSpan.FromSeconds(1) };
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.ExtractAsync(html, PageUri, selector, limits, CancellationToken.None, gate);

        await act.Should().ThrowAsync<SourceReadException>();
        (await gate.WaitAsync(TimeSpan.FromMilliseconds(500))).Should().BeTrue("the extraction stops at its next checkpoint");
        stopwatch.Elapsed.Should().BeLessThan(limits.Timeout + TimeSpan.FromSeconds(1));
        gate.Release();
    }

    /// <summary>
    /// Selector arguments inside selector arguments ran for days on a page of 150 siblings; they're refused, written
    /// plainly or hidden behind comments.
    /// </summary>
    [Theory]
    [InlineData("p:nth-child(n of p:nth-child(n of p:nth-child(n of p:nth-child(n of p))))", "without \"of\"")]
    [InlineData(":nth-last-child(n of :nth-last-child(n of :nth-last-child(n of :nth-last-child(n of p))))", "without \"of\"")]
    [InlineData(".last:/**/is(:/**/nth-child(n of :/**/nth-child(n of :/**/nth-child(n of :/**/nth-child(n of :/**/nth-child(n of :/**/nth-child(n of p)))))))", "comments")]
    [InlineData(".last:is(:nth-child(n :of :nth-child(n :of :nth-child(n :of :nth-child(n :of :nth-child(n :of :nth-child(n :of p)))))))", "can't use :is()")]
    [InlineData(".last:not(:nth-child(n <!--of :nth-child(n <!--of :nth-child(n <!--of p))))", ":not() takes only")]
    public async Task NestedSelectorArguments_AreRefused_AndTheSlotIsFree(string selector, string error)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var html = "<html><body>" + string.Concat(Enumerable.Repeat("<p>x</p>", 150)) + "<p class=\"last\">y</p></body></html>";
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.ExtractAsync(html, PageUri, selector, WebPageLimits.Default, CancellationToken.None, gate);

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage($"*{error}*");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
        gate.CurrentCount.Should().Be(1);
    }

    /// <summary>
    /// 1.5 MB of text inside 500 nested divs passes every parse limit; reading it took 29 s and 287 MB (806 MB through
    /// a selector) before the text was capped and its work bounded.
    /// </summary>
    private static string DeepText =>
        "<html><body>" + string.Concat(Enumerable.Repeat("<div>", 500)) + "<p>" + new string('w', 1_500_000) + "</p>" +
        string.Concat(Enumerable.Repeat("</div>", 500)) + "</body></html>";

    [Theory]
    [InlineData(null)]
    [InlineData("body > div")]
    public void ALotOfTextNestedDeeply_IsRefusedAfterParsing_Quickly(string? selector)
    {
        var html = DeepText;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();

        var act = () => WebPageExtractor.Extract(html, PageUri, selector);

        act.Should().Throw<SourceReadException>().WithMessage("The page nests too much text too deeply*");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(64 * 1024 * 1024);
    }

    /// <summary>
    /// With scripting off, noscript content parses as ordinary elements. It used to escape the text cap (which
    /// skipped it) while a selector or the main fallback still reached it: 805 MB through a selector, 815 MB
    /// without one, 447 MB for 300,000 characters, each stopped only after the fact.
    /// </summary>
    private static string InNoscript(string open, string close, int chars) =>
        "<html><body><noscript>" + open + string.Concat(Enumerable.Repeat("<div>", 500)) + "<p>" + new string('w', chars) + "</p>" +
        string.Concat(Enumerable.Repeat("</div>", 500)) + close + "</noscript></body></html>";

    public static TheoryData<string, string?> NoscriptPages => new()
    {
        { InNoscript("<div id=m>", "</div>", 1_500_000), "#m" },
        { InNoscript("<main>", "</main>", 1_500_000), null },
        { InNoscript("<main>", "</main>", 300_000), null }
    };

    [Theory]
    [MemberData(nameof(NoscriptPages))]
    public void NoscriptContent_IsRemovedBeforeAnythingReadsIt(string html, string? selector)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();

        string? text = null;
        var act = () => text = WebPageExtractor.Extract(html, PageUri, selector);

        if (selector is null)
            act.Should().NotThrow().Subject.Should().NotContain("www", "the noscript text is gone");
        else
            act.Should().Throw<SourceReadException>().WithMessage("*matched nothing*", "elements inside noscript can't be selected");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(64 * 1024 * 1024);
    }

    [Fact]
    public void APageWrappedInAForm_KeepsItsText_AndLosesOnlyTheControls()
    {
        // ASP.NET WebForms pages put the whole body in one form.
        var html = "<html><body><form id=aspnetForm><input type=hidden name=__VIEWSTATE value=abc123><article><h1>Plans</h1>" +
                   "<p>The Pro plan costs $20 a month and includes everything in Free, plus priority support for teams.</p>" +
                   "<p>Choose yearly billing to save two months on any plan.</p><select><option>Monthly</option></select>" +
                   "<button>Buy now</button></article></form></body></html>";

        var text = SourceText.Clean(WebPageExtractor.Extract(html, PageUri, null));
        var selected = SourceText.Clean(WebPageExtractor.Extract(html, PageUri, "article p"));

        text.Should().Contain("The Pro plan costs $20 a month").And.NotContainAny("__VIEWSTATE", "abc123", "Monthly", "Buy now");
        selected.Should().Contain("Choose yearly billing");
    }

    [Fact]
    public void LongShallowText_IsCutBeforeExtraction_AndStillRead()
    {
        var html = "<html><body><article>" + string.Concat(Enumerable.Range(0, 12_000).Select(i => $"<p>Paragraph {i:00000} has some words.</p>")) +
                   "<p>THE-END</p></article></body></html>";

        var text = WebPageExtractor.Extract(html, PageUri, null);

        text.Should().Contain("Paragraph 00000").And.EndWith("[... page truncated ...]");
        text.Should().NotContain("THE-END");
    }

    [Fact]
    public void WorkAfterParsing_HasItsOwnMemoryBudget_CheckedBetweenStages()
    {
        var html = "<html><body><article>" + string.Concat(Enumerable.Range(0, 2000).Select(i => $"<p>Paragraph {i}.</p>")) + "</article></body></html>";
        // The parse fits its budget, but the extraction budget is already spent when the first checkpoint comes.
        var limits = WebPageLimits.Default with { MaxExtractAllocationBytes = 1024 * 1024 };

        var act = () => WebPageExtractor.Extract(html, PageUri, null, limits);

        act.Should().Throw<SourceReadException>().WithMessage("Reading the page takes more than 1 MB of memory*");
        WebPageLimits.Default.ExtractAllocationBytes.Should().Be(4 * WebPageLimits.DefaultMaxParseAllocationBytes);
        WebPageExtractor.Extract(html, PageUri, null).Should().Contain("Paragraph 1999.");
    }

    [Fact]
    public void AFewOpenFormattingElements_AreFine()
    {
        var text = WebPageExtractor.Extract(Amplifying(3, 200), PageUri, null);

        text.Should().Contain("x");
    }

    [Fact]
    public void ElementsTheParserAddsItself_AreCountedWhileParsing()
    {
        // Each <table><td> makes table, tbody, tr and td: twice the start tags the prescan sees.
        var html = "<html><body>" + string.Concat(Enumerable.Repeat("<table><td>x</table>", 400)) + "</body></html>";
        var limits = WebPageLimits.Default with { MaxElements = 1000 };

        WebPageExtractor.Prescan(html).ElementBound.Should().BeLessThan(1000);
        var act = () => WebPageExtractor.Extract(html, PageUri, null, limits);

        act.Should().Throw<SourceReadException>().WithMessage("The page has more than 1,000 elements*");
    }

    [Fact]
    public void Prescan_BoundsTheElementsTheParserCanBuild()
    {
        var closedFormatting = WebPageExtractor.Prescan("<p><b>bold</b> text</p><div>a</div><div>b</div>");
        var openFormatting = WebPageExtractor.Prescan("<div><b><i></div><div>a</div><div>b</div>");

        closedFormatting.OpenFormatting.Should().Be(1);
        closedFormatting.ElementBound.Should().Be(closedFormatting.StartTags + 1, "only the text inside the open <b> counts (an over-estimate)");
        openFormatting.OpenFormatting.Should().Be(2);
        openFormatting.ElementBound.Should().BeGreaterThan(openFormatting.StartTags + 4, "both open elements can be re-created in each div");
    }

    [Fact]
    public async Task ASlowExtraction_TimesOut()
    {
        var html = "<html><body><article>" + string.Concat(Enumerable.Range(0, 50_000).Select(i => $"<p>Paragraph {i}.</p>")) + "</article></body></html>";
        var stopwatch = Stopwatch.StartNew();

        var act = () => ExtractAsync(html, WebPageLimits.Default with { Timeout = TimeSpan.FromMilliseconds(200) });

        (await act.Should().ThrowAsync<SourceReadException>()).WithMessage("Reading the page's text took longer than 0.2 seconds.");
        stopwatch.Elapsed.Should().BeLessThan(Fast);
    }

    [Fact]
    public async Task Cancellation_IsACancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => ExtractAsync(Nested(10), ct: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("<div><div><span>x</span></div></div>", 3)]
    [InlineData("<ul><li>one<li>two<li>three</ul><p>a<p>b<p>c", 1)]
    [InlineData("<div><img src=x><br><input></div>", 1)]
    [InlineData("<div><!-- <div><div><div> --></div>", 1)]
    [InlineData("<div><script>var s = '<div><div><div>';</script></div>", 1)]
    [InlineData("<div><br/><x-widget/></div>", 1)]
    [InlineData("a < b and c<d", 0)]
    public void Prescan_EstimatesDepthFromElementsThatMustBeClosed(string html, int depth)
    {
        WebPageExtractor.Prescan(html).Depth.Should().Be(depth);
    }

    [Fact]
    public void Prescan_CountsStartTags_OutsideCommentsAndScripts()
    {
        WebPageExtractor.Prescan("<ul><li>a<li>b</ul><!-- <p><p> --><script>'<b><b>'</script><br/>").StartTags.Should().Be(5);
    }
}
