using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using ReverseMarkdown;
using SmartReader;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// How much of a page extraction takes on: nesting depth, element count, time, and memory for the parse and for the
/// whole extraction (<see cref="MaxExtractAllocationBytes"/>, by default four times the parse's).
/// </summary>
public sealed record WebPageLimits(
    int MaxDepth,
    int MaxElements,
    TimeSpan Timeout,
    long MaxParseAllocationBytes = WebPageLimits.DefaultMaxParseAllocationBytes,
    long? MaxExtractAllocationBytes = null)
{
    /// <summary>Most the whole extraction may allocate, checked between its stages.</summary>
    public long ExtractAllocationBytes => MaxExtractAllocationBytes ?? 4 * MaxParseAllocationBytes;

    /// <summary>
    /// The default for the default <c>Sources:WebPage:MaxBytes</c> (2 MiB): 40 times the page size, since dense HTML
    /// allocates up to about 40 bytes per byte to parse.
    /// </summary>
    public const long DefaultMaxParseAllocationBytes = 80L * 1024 * 1024;

    public static WebPageLimits Default { get; } = new(512, 100_000, TimeSpan.FromSeconds(15));

    public static WebPageLimits From(WebPageSourceOptions options) =>
        new(options.MaxDepth, options.MaxElements, options.ExtractTimeout, options.EffectiveMaxParseAllocationBytes);
}

/// <summary>
/// Turns a web page into Markdown: the main text found by SmartReader (a port of Mozilla's Readability), or only
/// the elements a CSS selector picks, converted with ReverseMarkdown. Scripts, styles, forms, media and images are
/// dropped first, links are made absolute, and links that aren't http, https or mailto keep only their text.
/// Nothing here touches the network.
///
/// A hostile page must not crash or hold the worker: a page nested deeper than <see cref="WebPageLimits.MaxDepth"/>
/// or with more than <see cref="WebPageLimits.MaxElements"/> elements fails before SmartReader or ReverseMarkdown
/// (both recursive) see it, mostly before it is even parsed (<see cref="Prescan"/>), since the parser re-creates
/// open formatting elements in every new block and so can build millions of elements from a small page; SmartReader, whose cost grows faster than the page, only reads pages of up to
/// <see cref="ReadabilityMaxElements"/> elements; and <see cref="ExtractAsync"/> runs on its own thread, with a
/// large stack, under a time limit.
/// </summary>
public static class WebPageExtractor
{
    /// <summary>Longest Markdown kept, in characters.</summary>
    public const int MaxMarkdownChars = 200_000;

    /// <summary>
    /// Pages with more elements skip SmartReader and use the body without its navigation. Large real pages have
    /// under 10,000 (an encyclopedia article with references: about 9,000); SmartReader takes seconds at 15,000.
    /// </summary>
    public const int ReadabilityMaxElements = 15_000;

    /// <summary>
    /// Text kept for SmartReader and ReverseMarkdown, in characters, in document order: twice what the Markdown
    /// keeps (<see cref="MaxMarkdownChars"/>). Script, style and template text isn't counted (it is dropped).
    /// </summary>
    public const int MaxTextChars = 2 * MaxMarkdownChars;

    /// <summary>
    /// Most "text work" the stages after parsing take on: each kept character counted once per element it is nested
    /// in. SmartReader and ReverseMarkdown both copy text at every level, so a long text deep in a page costs both
    /// time and memory in proportion. Real pages: at most 2.2 million (a pricing page), across 32 pricing,
    /// changelog, docs, news, product, encyclopedia and status pages; 1.5 MB of text inside 500 nested divs: 756
    /// million.
    /// </summary>
    public const long MaxTextWork = 20_000_000;

    /// <summary>Longest an extraction waits for a free slot before the check is reported Busy.</summary>
    public static readonly TimeSpan SlotWaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Most formatting elements (<c>b</c>, <c>font</c>, ...) a page may leave open; real pages leave a few.</summary>
    public const int MaxOpenFormatting = 100;

    /// <summary>Stack for the extraction thread: deep enough for <see cref="WebPageLimits.MaxDepth"/> with margin.</summary>
    private const int ExtractionStackBytes = 16 * 1024 * 1024;

    public const int MaxSelectorLength = 500;

    /// <summary>
    /// Elements removed from the parsed document before anything reads it (the text cap, the selector, SmartReader,
    /// the fallback). Forms stay, without their controls: some sites wrap the whole page in one.
    /// </summary>
    private static readonly string[] DroppedElements =
    [
        "script", "style", "noscript", "template", "svg", "math", "canvas", "iframe", "frame", "frameset", "object",
        "embed", "applet", "input", "button", "select", "textarea", "option", "img", "picture", "source",
        "video", "audio", "track", "map", "dialog"
    ];

    /// <summary>Boilerplate dropped when the page has no readable article and the whole body is used instead.</summary>
    private static readonly string[] FallbackBoilerplate =
    [
        "header", "footer", "nav", "aside", "[role=navigation]", "[role=banner]", "[role=contentinfo]",
        "[role=complementary]", "[role=dialog]", "[aria-hidden=true]", "[hidden]", "[class*=sidebar]", "[id*=sidebar]",
        "[class*=navbar]", "[class*=breadcrumb]", "[class*=cookie]", "[id*=cookie]", "[class*=skip-link]"
    ];

    /// <summary>
    /// A page with a password field, or at one of <see cref="SignInPaths"/>, is a sign-in page when it says less than
    /// this. Real pages with a sign-in box in their header say more.
    /// </summary>
    private const int SignInMaxChars = 1500;

    private static readonly HashSet<string> SignInPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "login", "log-in", "signin", "sign-in", "sign_in", "sso"
    };

    private static readonly HashSet<string> LinkSchemes = new(StringComparer.OrdinalIgnoreCase) { "http", "https", "mailto" };

    /// <summary>
    /// <see cref="Extract"/> on a dedicated thread with a large stack, within <see cref="WebPageLimits.Timeout"/>.
    /// Throws <see cref="SourceReadException"/> when it runs out; the extraction then stops at its next checkpoint.
    /// </summary>
    public static async Task<string> ExtractAsync(
        string html, Uri pageUri, string? selector, WebPageLimits limits, CancellationToken cancellationToken,
        SemaphoreSlim? gate = null, TimeSpan? slotWait = null, IReadOnlyCollection<string>? alsoDropped = null)
    {
        // At most so many extractions at once (Sources:WebPage:MaxConcurrentExtractions); the slot is released when
        // the extraction thread really ends, even after a timeout. Waiting for one is short: a busy process says so
        // (Busy, retried later) rather than holding the check, or failing a healthy source.
        if (gate is not null && !await gate.WaitAsync(slotWait ?? SlotWaitTimeout, cancellationToken))
            throw new SourceBusyException("Every web page extraction slot is busy; the check will be retried.");

        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            string? text = null;
            Exception? error = null;
            try
            {
                text = Extract(html, pageUri, selector, limits, budget.Token, alsoDropped);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                // Free the slot before the caller resumes, so its next extraction can start at once.
                budget.Dispose();
                gate?.Release();
            }

            if (error is null)
                result.TrySetResult(text!);
            else
                result.TrySetException(error);
        }, ExtractionStackBytes)
        {
            IsBackground = true,
            Name = "Web page extraction"
        };
        try
        {
            thread.Start();
        }
        catch
        {
            budget.Dispose();
            gate?.Release();
            throw;
        }

        try
        {
            return await result.Task.WaitAsync(limits.Timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            try
            {
                budget.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The extraction finished meanwhile.
            }

            if (ex is TimeoutException)
                throw new SourceReadException(
                    $"Reading the page's text took longer than {limits.Timeout.TotalSeconds:0.#} seconds.", ex);
            throw;
        }
    }

    /// <summary>
    /// The page's text as Markdown. With <paramref name="selector"/>, the matching elements in document order;
    /// otherwise the main article under its title, or the body without navigation when the page has no article.
    /// Throws <see cref="SourceReadException"/> when the page passes <paramref name="limits"/>, or the selector
    /// is invalid or matches nothing. Runs on the calling thread: use <see cref="ExtractAsync"/> for pages from the
    /// network. <paramref name="alsoDropped"/> names more elements to remove with the rest (inbound email drops forms).
    /// </summary>
    public static string Extract(
        string html, Uri pageUri, string? selector, WebPageLimits? limits = null, CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? alsoDropped = null)
    {
        limits ??= WebPageLimits.Default;
        // A selector saved before the complexity cap is refused, with the reason, before the page is parsed.
        if (ValidateSelector(selector) is { } selectorProblem)
            throw new SourceReadException(selectorProblem);

        // Parsing takes time that grows with the page, and with the square of its nesting, and a few unclosed
        // formatting elements can make it build millions of elements, so pages past the limits are refused unparsed.
        var prescan = Prescan(html);
        if (prescan.Depth > 2 * limits.MaxDepth)
            throw TooDeep(limits);
        if (prescan.OpenFormatting > MaxOpenFormatting)
            throw new SourceReadException(
                $"The page leaves more than {MaxOpenFormatting} formatting elements open, so its text isn't read.");
        if (prescan.ElementBound > limits.MaxElements)
            throw TooManyElements(limits);

        // The prescan can't predict every way the parser multiplies elements (end tags it ignores in table cells,
        // SVG and MathML text), so the parse itself is watched: at every token it must stay within its memory
        // budget, measured on this thread, and it stops once it has created more elements than allowed.
        var created = 0;
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var parser = new HtmlParser(new HtmlParserOptions
        {
            // AngleSharp flattens deeper elements into siblings. Keep one excess level so
            // Measure can reject an over-limit page before extraction changes its meaning.
            MaximumDepth = limits.MaxDepth + 1,
            OnCreated = (_, _) =>
            {
                if (++created > limits.MaxElements)
                    throw TooManyElements(limits);
            },
            OnToken = (_, _) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore > limits.MaxParseAllocationBytes)
                    throw new SourceReadException(
                        $"Reading the page takes more than {limits.MaxParseAllocationBytes / (1024 * 1024)} MB of memory, so its text isn't read.");
            }
        });
        // Synchronous, so the callbacks run, and the memory is counted, on this thread.
        using var document = parser.ParseDocument(html);
        var elements = Measure(document, limits);
        var baseUri = BaseUri(document, pageUri);
        var asksToSignIn = string.IsNullOrWhiteSpace(selector) && AsksToSignIn(document, pageUri);

        // Dropped content is removed before anything reads the document, so it can never be selected or reach the
        // fallback uncut. With scripting off, <noscript> content parses as ordinary elements.
        foreach (var element in document.QuerySelectorAll(string.Join(',', DroppedElements.Concat(alsoDropped ?? []))).ToList())
            element.Remove();
        LimitText(document);

        // Between the stages that follow: stop when cancelled or out of time, and when the whole extraction has
        // allocated more than its budget (four times the parse's by default).
        void Checkpoint()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore > limits.ExtractAllocationBytes)
                throw new SourceReadException(
                    $"Reading the page takes more than {limits.ExtractAllocationBytes / (1024 * 1024)} MB of memory, so its text isn't read.");
        }

        Checkpoint();

        string contentHtml;
        string? title = null;
        if (!string.IsNullOrWhiteSpace(selector))
        {
            // Matching can't backtrack (WebPageSelector), and stops at the checkpoint or past its own budget.
            var matches = WebPageSelector.SelectAll(document, selector, Checkpoint);

            if (matches.Count == 0)
                throw new SourceReadException($"The CSS selector \"{selector}\" matched nothing on the page.");

            // Nested matches (div and div > div) would repeat text; keep the outermost. Matches come in document order,
            // so a match's descendants follow it directly.
            var outermost = new List<IElement>();
            foreach (var match in matches)
            {
                if (outermost.Count == 0 || !IsInside(match, outermost[^1]))
                    outermost.Add(match);
            }
            foreach (var match in outermost)
                Prepare(match, baseUri);
            contentHtml = string.Join("\n", outermost.Select(m => m.OuterHtml));
        }
        else
        {
            (contentHtml, title) = MainContent(document, baseUri, elements, limits, cancellationToken);
        }

        Checkpoint();
        var markdown = ToMarkdown(contentHtml);
        Checkpoint();
        if (string.IsNullOrWhiteSpace(markdown))
            return "";
        if (asksToSignIn && markdown.Length < SignInMaxChars)
            throw new SourceReadException("The page asks people to sign in, and Arxtic reads pages without an account.");
        if (!string.IsNullOrWhiteSpace(title) && !HasTopHeading(markdown))
            markdown = $"# {title.Trim()}\n\n{markdown}";

        return markdown.Length > MaxMarkdownChars
            ? markdown[..MaxMarkdownChars] + "\n\n[... page truncated ...]"
            : markdown;
    }

    /// <summary>
    /// Null when <paramref name="selector"/> is a valid CSS selector within the complexity cap
    /// (<see cref="WebPageSelector.Validate"/>), otherwise what is wrong.
    /// </summary>
    public static string? ValidateSelector(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return null;
        if (selector.Length > MaxSelectorLength)
            return $"The CSS selector must be {MaxSelectorLength} characters or less.";

        return WebPageSelector.Validate(selector);
    }

    private static bool AsksToSignIn(IHtmlDocument document, Uri pageUri) =>
        pageUri.Segments.Any(s => SignInPaths.Contains(s.Trim('/')))
        || document.QuerySelectorAll("input").Any(i => string.Equals(i.GetAttribute("type")?.Trim(), "password", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Counts the page's elements and checks its depth without recursion, failing as soon as either passes the
    /// limits. Returns the element count.
    /// </summary>
    private static int Measure(IHtmlDocument document, WebPageLimits limits)
    {
        var count = 0;
        var pending = new Stack<(IElement Element, int Depth)>();
        if (document.DocumentElement is { } root)
            pending.Push((root, 1));

        while (pending.Count > 0)
        {
            var (element, depth) = pending.Pop();
            if (depth > limits.MaxDepth)
                throw TooDeep(limits);
            if (++count > limits.MaxElements)
                throw TooManyElements(limits);

            foreach (var child in element.Children)
                pending.Push((child, depth + 1));
        }

        return count;
    }

    /// <summary>
    /// Keeps the first <see cref="MaxTextChars"/> characters of text, in document order, and empties the rest; then
    /// refuses the page when its text work passes <see cref="MaxTextWork"/>. Runs without recursion.
    /// </summary>
    private static void LimitText(IHtmlDocument document)
    {
        long kept = 0, work = 0;
        var pending = new Stack<(INode Node, int Depth)>();
        pending.Push((document, 0));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            if (node is IText text)
            {
                var room = MaxTextChars - kept;
                if (text.Data.Length > room)
                    text.Data = room > 0 ? text.Data[..(int)room] : string.Empty;
                kept += text.Data.Length;
                work += (long)text.Data.Length * depth;
                continue;
            }

            if (node is IElement element && UncountedText.Contains(element.LocalName))
                continue;

            var children = node.ChildNodes;
            for (var i = children.Length - 1; i >= 0; i--)
                pending.Push((children[i], depth + 1));
        }

        if (work > MaxTextWork)
            throw new SourceReadException(
                "The page nests too much text too deeply to read in time, so its text isn't read.");
    }

    /// <summary>
    /// Elements whose text isn't kept or counted. They are removed before the text cap runs; this only guards
    /// against one being added back.
    /// </summary>
    private static readonly HashSet<string> UncountedText = new(DroppedElements, StringComparer.OrdinalIgnoreCase);

    private static SourceReadException TooDeep(WebPageLimits limits) =>
        new($"The page nests elements more than {limits.MaxDepth} levels deep, so its text isn't read.");

    private static SourceReadException TooManyElements(WebPageLimits limits) =>
        new($"The page has more than {limits.MaxElements:N0} elements, so its text isn't read.");

    /// <summary>Elements whose end tag may be left out, or that have none: the estimate doesn't count them.</summary>
    private static readonly HashSet<string> UncountedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
        "html", "head", "body", "p", "li", "dt", "dd", "tr", "td", "th", "thead", "tbody", "tfoot", "colgroup",
        "caption", "option", "optgroup", "rb", "rt", "rtc", "rp"
    };

    /// <summary>The HTML parser's formatting elements: while open, they are re-created inside every new block.</summary>
    private static readonly HashSet<string> FormattingElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "b", "big", "code", "em", "font", "i", "nobr", "s", "small", "strike", "strong", "tt", "u"
    };

    private static bool IsForeignRoot(string name) =>
        name.Equals("svg", StringComparison.OrdinalIgnoreCase) || name.Equals("math", StringComparison.OrdinalIgnoreCase);

    /// <summary>HTML start tags that end SVG or MathML content (the HTML parser's "in foreign content" list).</summary>
    private static readonly HashSet<string> BreaksOutOfForeignContent = new(StringComparer.OrdinalIgnoreCase)
    {
        "b", "big", "blockquote", "body", "br", "center", "code", "dd", "div", "dl", "dt", "em", "embed", "h1", "h2",
        "h3", "h4", "h5", "h6", "head", "hr", "i", "img", "li", "listing", "menu", "meta", "nobr", "ol", "p", "pre",
        "ruby", "s", "small", "span", "strong", "strike", "sub", "sup", "table", "tt", "u", "ul", "var", "font"
    };

    private static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "textarea", "title", "xmp", "iframe", "noembed", "noframes", "plaintext"
    };

    /// <summary>What <see cref="Prescan"/> finds.</summary>
    /// <param name="Depth">An estimate of how deep the page nests (elements with optional or no end tags aren't counted).</param>
    /// <param name="StartTags">Start tags outside comments and raw text.</param>
    /// <param name="OpenFormatting">The most formatting elements open at once.</param>
    /// <param name="ElementBound">
    /// An upper bound on the elements the parser can build: one per start tag, plus, wherever the parser may
    /// re-create the open formatting elements (at each start tag and run of text), one per formatting element open
    /// there. A page whose formatting elements are closed scores about its start tag count.
    /// </param>
    internal readonly record struct PrescanResult(int Depth, int StartTags, int OpenFormatting, long ElementBound);

    /// <summary>
    /// A cheap, linear look at the page before it is parsed. Comments and raw text are skipped. The depth can be
    /// wrong for badly formed pages, so it is only used to refuse pages far past the limit.
    /// </summary>
    internal static PrescanResult Prescan(string html)
    {
        int depth = 0, maxDepth = 0, i = 0, startTags = 0, maxOpenFormatting = 0, foreign = 0;
        long bound = 0;
        var openFormatting = new List<string>();
        var textSince = 0;

        while ((i = html.IndexOf('<', i)) >= 0 && i < html.Length - 1)
        {
            if (i > textSince)
                bound += openFormatting.Count; // a run of text

            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (end < 0)
                    break;
                i = textSince = end + 3;
                continue;
            }

            var closing = html[i + 1] == '/';
            var start = closing ? i + 2 : i + 1;
            var nameEnd = start;
            while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] == '-'))
                nameEnd++;
            if (nameEnd == start || !char.IsAsciiLetter(html[start]))
            {
                textSince = i;
                i++;
                continue;
            }

            var name = html[start..nameEnd];
            var tagEnd = html.IndexOf('>', nameEnd);
            if (tagEnd < 0)
                break;

            if (IsForeignRoot(name))
                foreign = closing ? Math.Max(0, foreign - 1) : html[tagEnd - 1] == '/' ? foreign : foreign + 1;
            else if (!closing && foreign > 0 && BreaksOutOfForeignContent.Contains(name))
                foreign = 0;

            if (closing)
            {
                if (!UncountedElements.Contains(name) && depth > 0)
                    depth--;
                if (FormattingElements.Contains(name)
                    && openFormatting.FindLastIndex(f => f.Equals(name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at)
                    openFormatting.RemoveAt(at);
            }
            else
            {
                startTags++;
                bound += 1 + openFormatting.Count;
                // Inside SVG and MathML, style, title and script are ordinary elements, not raw text.
                if (foreign == 0 && RawTextElements.Contains(name))
                {
                    var end = html.IndexOf("</" + name, tagEnd, StringComparison.OrdinalIgnoreCase);
                    if (end < 0)
                        break;
                    tagEnd = end;
                }
                else if (html[tagEnd - 1] != '/')
                {
                    if (!UncountedElements.Contains(name))
                        maxDepth = Math.Max(maxDepth, ++depth);
                    if (FormattingElements.Contains(name))
                    {
                        openFormatting.Add(name);
                        maxOpenFormatting = Math.Max(maxOpenFormatting, openFormatting.Count);
                    }
                }
            }

            i = textSince = tagEnd + 1;
        }

        if (html.Length > textSince)
            bound += openFormatting.Count;

        return new PrescanResult(maxDepth, startTags, maxOpenFormatting, bound);
    }

    private static bool IsInside(IElement element, IElement ancestor)
    {
        for (var parent = element.ParentElement; parent is not null; parent = parent.ParentElement)
        {
            if (ReferenceEquals(parent, ancestor))
                return true;
        }

        return false;
    }

    // Serialization and SmartReader can change the shape of the tree. Keep one extra level
    // for Measure to detect, just as on the initial parse.
    internal static IHtmlDocument ParseReadabilityHtml(string html, WebPageLimits limits)
    {
        var parser = new HtmlParser(new HtmlParserOptions { MaximumDepth = limits.MaxDepth + 1 });
        var document = parser.ParseDocument(html);
        try
        {
            Measure(document, limits);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static (string Html, string? Title) MainContent(
        IHtmlDocument document, Uri baseUri, int elements, WebPageLimits limits, CancellationToken cancellationToken)
    {
        var body = document.Body;
        if (body is null)
            return (string.Empty, document.Title);

        if (elements > ReadabilityMaxElements)
            return Fallback(document, body, baseUri);

        // SmartReader reads a copy (dropped elements are already gone); the original stays intact for the fallback.
        using var copy = ParseReadabilityHtml(document.DocumentElement.OuterHtml, limits);

        Article? article = null;
        try
        {
            // SmartReader makes links absolute against the URI it is given, so give it the base.
            using var reader = new Reader(baseUri.ToString(), copy) { Debug = false, MaxElemsToParse = ReadabilityMaxElements };
            article = reader.GetArticleAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // SmartReader failed on this page; fall back to the body.
        }

        // SmartReader turns a cancellation into an unreadable article; don't go on to the fallback.
        cancellationToken.ThrowIfCancellationRequested();

        if (article is { IsReadable: true } && !string.IsNullOrWhiteSpace(article.TextContent))
        {
            using var content = ParseReadabilityHtml($"<html><body>{article.Content}</body></html>", limits);
            Prepare(content.Body!, baseUri);
            return (content.Body!.InnerHtml, Clean(article.Title) ?? Clean(document.Title));
        }

        return Fallback(document, body, baseUri);
    }

    /// <summary>The page's <c>main</c> (else its body) without navigation, headers, footers and the like.</summary>
    private static (string Html, string? Title) Fallback(IHtmlDocument document, IHtmlElement body, Uri baseUri)
    {
        var main = document.QuerySelector("main, [role=main]") ?? body;
        foreach (var element in main.QuerySelectorAll(string.Join(',', FallbackBoilerplate)).ToList())
            element.Remove();
        Prepare(main, baseUri);
        return (main.InnerHtml, Clean(document.Title));
    }

    /// <summary>Drops scripts, media and form controls, and resolves or unwraps links, in place.</summary>
    private static void Prepare(IElement root, Uri baseUri)
    {
        foreach (var element in root.QuerySelectorAll(string.Join(',', DroppedElements)).ToList())
            element.Remove();

        // Preformatted text with markup inside (<pre>text <em><code>name</code></em></pre>) becomes plain text in one
        // <code>, which the converter fences; otherwise it would keep only the inner <code>.
        foreach (var pre in root.QuerySelectorAll("pre").ToList())
        {
            var onlyCode = pre.Children.Length == 1 && pre.Children[0].LocalName == "code"
                && pre.ChildNodes.All(n => n == pre.Children[0] || string.IsNullOrWhiteSpace(n.TextContent));
            if (onlyCode)
                continue;

            var code = pre.Owner!.CreateElement("code");
            code.TextContent = pre.TextContent;
            pre.TextContent = string.Empty;
            pre.AppendChild(code);
        }

        foreach (var anchor in root.QuerySelectorAll("a").ToList())
        {
            // A link around nothing but a dropped image would become "[](url)".
            if (string.IsNullOrWhiteSpace(anchor.TextContent))
            {
                anchor.Remove();
                continue;
            }

            var href = anchor.GetAttribute("href")?.Trim();
            if (!string.IsNullOrEmpty(href) && !href.StartsWith('#')
                && Uri.TryCreate(baseUri, href, out var target) && LinkSchemes.Contains(target.Scheme))
            {
                var keep = target.AbsoluteUri;
                foreach (var attribute in anchor.Attributes.ToList())
                    anchor.RemoveAttribute(attribute.Name);
                anchor.SetAttribute("href", keep);
                continue;
            }

            // A fragment, script or unparseable link: keep its text only.
            anchor.Replace([.. anchor.ChildNodes]);
        }
    }

    private static string ToMarkdown(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var config = new Config { GithubFlavored = true };
        config.Tags.Unknown = Config.UnknownTagsOption.Bypass;
        config.Formatting.RemoveComments = true;
        config.Formatting.ListBulletChar = '-';
        config.Formatting.CleanupSpaces = true;
        config.Links.SmartHref = true;
        return new Converter(config).Convert(html).Trim();
    }

    private static Uri BaseUri(IHtmlDocument document, Uri pageUri)
    {
        var href = document.QuerySelector("base[href]")?.GetAttribute("href");
        return href is not null && Uri.TryCreate(pageUri, href, out var resolved)
            && resolved.Scheme is "http" or "https"
            ? resolved
            : pageUri;
    }

    private static string? Clean(string? title) =>
        string.IsNullOrWhiteSpace(title) ? null : string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether the content has its own top-level heading, which makes the page title redundant.</summary>
    private static bool HasTopHeading(string markdown) =>
        markdown.StartsWith("# ", StringComparison.Ordinal) || markdown.Contains("\n# ", StringComparison.Ordinal);
}
