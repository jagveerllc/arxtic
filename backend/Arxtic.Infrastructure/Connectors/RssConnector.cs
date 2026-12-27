using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.Feeds;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector for RSS and Atom feeds: the feed as Markdown, and each entry with a key that stays the same, for "Add new
/// items". Checks are conditional when the feed sends validators. A public help center's address reads its articles
/// (<see cref="ZendeskHelpCenter"/>).
///
/// ConnectionConfig expected JSON:
/// {
///   "feedUrl": "https://example.com/feed.xml",
///   "maxItems": 25   // optional, defaults to 25, at most 100
/// }
/// </summary>
public sealed class RssConnector(OutboundHttp http, AppSecret app, ILogger<RssConnector> logger) : ISourceConnector
{
    public const int DefaultMaxItems = 25;
    public const int MaxItemsLimit = 100;
    private const int MaxUrlChars = 2000;
    private const int MaxItemTextChars = 2000;
    private const int MaxSummaryChars = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        logger.LogDebug("Fetching RSS/Atom feed for source {SourceId}", source.Id);

        var settings = app.OpenSettingsToRead(source);
        if (ValidateConfig(settings) is { } wrong)
            throw new SourceReadException(wrong);
        var config = ParseConfig(settings)!;

        var maxItems = config.MaxItems ?? DefaultMaxItems;
        var articles = ZendeskHelpCenter.ArticlesOf(config.FeedUrl!, maxItems);
        var response = await http.SendAsync(new OutboundRequest(articles ?? config.FeedUrl!)
        {
            Headers =
            [
                new("Accept", Feed.MediaTypes),
                .. SourceRequests.IfChanged(previous)
            ],
            MaxBytes = articles is null ? SourceRequests.MaxBytes : ZendeskHelpCenter.MaxBytes
        }, cancellationToken);
        if (response.IsNotModified)
            return ConnectorFetch.Unmodified(response.ETag, response.LastModified);
        response.EnsureSuccess();

        var (text, items) = Normalize(articles is null ? response.Text : ZendeskHelpCenter.ToFeed(response.Text), response.Url, maxItems);

        return ConnectorFetch.Content(text, response.MediaType ?? "application/rss+xml", response.ETag, response.LastModified, items);
    }

    /// <summary>The feed as Markdown, and its first <paramref name="maxItems"/> items. Throws when it isn't a feed.</summary>
    internal static (string Text, IReadOnlyList<SourceItem> Items) Normalize(string xml, Uri? address, int maxItems)
    {
        Feed feed;
        try
        {
            feed = Feed.Read(xml, address);
        }
        catch (InvalidDataException ex)
        {
            throw new SourceReadException(ex.Message, ex);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {OrElse(feed.Title, "RSS Feed")}");
        if (feed.Description != "")
            sb.AppendLine(feed.Description);
        sb.AppendLine();

        var items = new List<SourceItem>();
        foreach (var item in feed.Items.Take(maxItems))
        {
            sb.AppendLine($"## {OrElse(item.Title, "(no title)")}");
            if (item.PublishedAt is { } date)
                sb.AppendLine($"*{date.UtcDateTime:yyyy-MM-dd HH:mm} UTC{(item.UpdatedAt > date ? $", updated {item.UpdatedAt:yyyy-MM-dd HH:mm}" : "")}*");
            if (item.Summary != "")
                sb.AppendLine(Shorten(item.Summary, MaxSummaryChars));
            if (item.Url is not null)
                sb.AppendLine($"Link: {item.Url}");
            sb.AppendLine();

            items.Add(new SourceItem(
                item.Id,
                item.Title == "" ? null : item.Title,
                item.Url?.ToString(),
                item.PublishedAt,
                item.Summary == "" ? null : Shorten(item.Summary, MaxItemTextChars)));
        }

        if (items.Count == 0)
            sb.AppendLine("*No items in feed.*");

        return (sb.ToString(), items);
    }

    private static string OrElse(string text, string empty) => text == "" ? empty : text;

    private static string Shorten(string text, int max) => text.Length > max ? TextCut.Prefix(text, max) + "..." : text;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Rss, "RSS", ConnectorGroup.Web, CredentialProvider: null, CredentialNeed.None, [],
        [
            new ConfigField("feedUrl", "Feed address", ConfigFieldKind.Url, Required: true,
                Help: "An RSS or Atom feed, or a public Zendesk help center or one section of it.", Placeholder: "https://example.com/feed.xml", MaxLength: MaxUrlChars),
            new ConfigField("maxItems", "Most items", ConfigFieldKind.Number, Required: false, Min: 1, Max: MaxItemsLimit,
                Help: $"The newest entries read; {DefaultMaxItems} when empty.")
        ],
        HookModes: [], AppHook: false, ListsItems: true, CheckInterval.Daily, Available: true);

    public string? ValidateConfig(string? connectionConfig)
    {
        if (ParseConfig(connectionConfig) is not { } config)
            return "A feed source needs an address: {\"feedUrl\": \"https://...\", \"maxItems\": optional number}.";
        if (http.Check(config.FeedUrl) is { } wrong)
            return wrong;
        if (config.FeedUrl!.Length > MaxUrlChars)
            return $"The address must be {MaxUrlChars} characters or less.";
        return config.MaxItems is < 1 or > MaxItemsLimit ? $"maxItems must be between 1 and {MaxItemsLimit}." : null;
    }

    public string? Destination(string? connectionConfig) => ISourceConnector.Origin(ParseConfig(connectionConfig)?.FeedUrl);

    private static RssConfig? ParseConfig(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            return JsonSerializer.Deserialize<RssConfig>(raw, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record RssConfig(string? FeedUrl, int? MaxItems);
}
