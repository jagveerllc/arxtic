using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector for a public web page: fetches it (no JavaScript is run) and keeps its main text as Markdown, or only
/// the part a CSS selector picks (see <see cref="WebPageExtractor"/>). An unchanged page isn't sent again. A link to a
/// Google Doc or Sheet that anyone can open reads the file (<see cref="GooglePublicFile"/>).
///
/// ConnectionConfig:
/// {
///   "url": "https://example.com/pricing",
///   "selector": "#plans"     // optional CSS selector
/// }
/// </summary>
public sealed class WebPageConnector(
    OutboundHttp http, AppSecret app, IOptions<SourcesOptions> options, WebPageExtractionGate gate, ILogger<WebPageConnector> logger) : ISourceConnector
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly HashSet<string> HtmlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html", "application/xhtml+xml"
    };

    private const string CsvType = "text/csv";

    /// <summary>
    /// Kept as they are, but for CSV, which becomes a table. Some documentation sites answer with Markdown, and a
    /// published sheet is CSV.
    /// </summary>
    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/plain", "text/markdown", "text/x-markdown", CsvType
    };

    private readonly WebPageSourceOptions _options = options.Value.WebPage;

    private readonly WebPageLimits _limits = WebPageLimits.From(options.Value.WebPage);

    /// <summary>How long to wait for a free extraction slot before the check is Busy. Tests shorten it.</summary>
    internal TimeSpan SlotWait { get; init; } = WebPageExtractor.SlotWaitTimeout;

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var config = ParseConfig(app.OpenSettingsToRead(source))
                     ?? throw new SourceReadException("The web page source has no URL.");
        // A selector saved before the complexity cap fails the check, with the reason, before the page is fetched.
        if (WebPageExtractor.ValidateSelector(config.Selector) is { } selectorProblem)
            throw new SourceReadException(selectorProblem);
        logger.LogDebug("Fetching web page for source {SourceId}", source.Id);

        var googleFile = GooglePublicFile.ExportOf(config.Url!);
        var response = await http.SendAsync(new OutboundRequest(googleFile ?? config.Url!)
        {
            Headers =
            [
                new("User-Agent", _options.UserAgent), new("Accept", "text/html,application/xhtml+xml;q=0.9,text/plain;q=0.8,*/*;q=0.1"),
                .. SourceRequests.IfChanged(previous)
            ],
            MaxBytes = _options.MaxBytes
        }, cancellationToken);
        if (response.IsNotModified)
            return ConnectorFetch.Unmodified(response.ETag, response.LastModified);
        if (googleFile is not null && GooglePublicFile.IsRefusal(response))
            throw new SourceReadException(GooglePublicFile.NotPublic);
        response.EnsureSuccess();

        var type = response.ContentHeaders.ContentType ??= new("text/html");
        var isHtml = HtmlTypes.Contains(type.MediaType!);
        var isCsv = CsvType.Equals(type.MediaType, StringComparison.OrdinalIgnoreCase);
        if (!isHtml && !TextTypes.Contains(type.MediaType!))
            throw new SourceReadException($"The page is {type.MediaType}, not HTML or text.");
        if (!isHtml && !string.IsNullOrWhiteSpace(config.Selector))
            throw new SourceReadException($"The page is {type.MediaType}, so a CSS selector can't pick a part of it.");

        string text;
        if (isHtml)
        {
            type.CharSet ??= MetaCharset(response.Body);
            text = await WebPageExtractor.ExtractAsync(response.Text, response.Url, config.Selector, _limits, cancellationToken, gate.Slots, SlotWait);
        }
        else
        {
            text = isCsv ? TableText.FromCsv(response.Text) : response.Text;
            if (text.Length > WebPageExtractor.MaxMarkdownChars)
                text = text[..WebPageExtractor.MaxMarkdownChars] + "\n\n[... page truncated ...]";
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new SourceReadException("The page has no readable text. If it needs JavaScript to show its content, use its feed or API instead, or paste the text as notes.");

        return ConnectorFetch.Content(text, isHtml || isCsv ? "text/markdown" : type.MediaType, response.ETag, response.LastModified);
    }

    public ConnectorDescriptor Describe() => new(
        ConnectorType.WebPage, "Web page", ConnectorGroup.Web, CredentialProvider: null, CredentialNeed.None, [],
        [
            new ConfigField("url", "Page address", ConfigFieldKind.Url, Required: true,
                Help: "A public page, or a Google Doc or Sheet that anyone with the link can open.", Placeholder: "https://example.com/pricing", MaxLength: 2000),
            new ConfigField("selector", "Part of the page", ConfigFieldKind.Text, Required: false,
                Help: "A CSS selector for the part to watch, such as #plans. Empty reads the main text.", MaxLength: 500)
        ],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Daily, Available: true);

    public string? ValidateConfig(string? connectionConfig)
    {
        var config = ParseConfig(connectionConfig);
        if (config is null)
            return "A web page source needs a URL: {\"url\": \"https://...\", \"selector\": optional CSS selector}.";

        if (http.Check(config.Url) is { } wrong)
            return wrong;
        if (config.Url!.Length > 2000)
            return "The URL must be 2000 characters or less.";

        // 400 invalid-config: an invalid selector, or one past the complexity cap (WebPageSelector).
        if (WebPageExtractor.ValidateSelector(config.Selector) is { } selectorProblem)
            throw new InvalidConfigException(selectorProblem);
        return null;
    }

    public string? Destination(string? connectionConfig) => ISourceConnector.Origin(ParseConfig(connectionConfig)?.Url);

    /// <summary>The charset a page declares in a <c>meta</c> tag within its first 2 KB, if any.</summary>
    internal static string? MetaCharset(byte[] bytes)
    {
        var head = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
        var match = System.Text.RegularExpressions.Regex.Match(
            head, """<meta[^>]+charset\s*=\s*["']?\s*([A-Za-z0-9_\-:.]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static WebPageConfig? ParseConfig(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var config = JsonSerializer.Deserialize<WebPageConfig>(raw, JsonOptions);
            return string.IsNullOrWhiteSpace(config?.Url) ? null : config with { Url = config.Url.Trim() };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal sealed record WebPageConfig(string? Url, string? Selector);
}

/// <summary>
/// The process's extraction slots (<c>Sources:WebPage:MaxConcurrentExtractions</c>), so hostile pages can't stack up.
/// One per process, registered as a singleton.
/// </summary>
public sealed class WebPageExtractionGate(IOptions<SourcesOptions> options)
{
    public SemaphoreSlim Slots { get; } = new(options.Value.WebPage.MaxConcurrentExtractions, options.Value.WebPage.MaxConcurrentExtractions);
}
