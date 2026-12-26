using Arxtic.Application.Sources.InboundEmail;

namespace Arxtic.Infrastructure.Connectors.InboundEmail;

/// <summary>How many email bodies are converted at once in this process, and how long a delivery waits for a turn.</summary>
public sealed class InboundHtmlGate
{
    public const int Slots = 2;
    public static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(10);

    public SemaphoreSlim Semaphore { get; } = new(Slots, Slots);
}

/// <summary>
/// <see cref="IInboundHtml"/> through the web page connector's extractor (<see cref="WebPageExtractor"/>), the one HTML
/// sanitizer the backend has: the same guards on depth, element count, memory and time, on its own thread; scripts,
/// styles, comments, media, images, frames and form controls dropped, and forms too; links kept only for http, https
/// and mailto. The whole body is converted (a selector of <c>body</c>), not the main article a web page gets. There's
/// no page to resolve links against, so a relative link (and one an email's <c>&lt;base&gt;</c> doesn't make absolute)
/// keeps only its text. Nothing is fetched: the extractor never loads a resource.
/// </summary>
public sealed class InboundHtml(InboundHtmlGate gate) : IInboundHtml
{
    /// <summary>A base with no host: a relative link resolves to an <c>about:</c> URL, which isn't kept.</summary>
    private static readonly Uri NoBase = new("about:blank");

    private static readonly string[] AlsoDropped = ["form"];

    /// <summary>The parse's memory budget: as for a web page, 40 times the HTML, from 80 MiB up to 256 MiB.</summary>
    internal static WebPageLimits LimitsFor(string html) => WebPageLimits.Default with
    {
        MaxParseAllocationBytes = Math.Clamp(40L * html.Length, WebPageLimits.DefaultMaxParseAllocationBytes, 256L * 1024 * 1024)
    };

    public Task<string> ToMarkdownAsync(string html, CancellationToken ct) =>
        WebPageExtractor.ExtractAsync(html, NoBase, "body", LimitsFor(html), ct, gate.Semaphore, InboundHtmlGate.SlotWait, AlsoDropped);
}
