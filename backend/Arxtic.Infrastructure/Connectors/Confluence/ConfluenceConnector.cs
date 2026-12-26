using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Arxtic.Infrastructure.Connectors.Jira;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Confluence;

/// <summary>
/// A Confluence page and, when asked, the pages below it (CONTRACTS C39.3), through the project's Confluence account
/// (<see cref="AtlassianApi"/>). Both kinds of site answer <c>GET …/content/search?cql=…</c> with the pages' rendered
/// bodies, which are read like any web page (<see cref="WebPageExtractor"/>).
/// <list type="bullet">
/// <item>The page comes first, then the newest <see cref="MaxPagesBelow"/> pages below it by title, each under its title.
/// There is no change signal: the text's hash decides.</item>
/// <item>Each page below is an item keyed <c>confluence:&lt;page number&gt;</c> with its first
/// <see cref="IssueText.MaxDescriptionChars"/> characters.</item>
/// </list>
/// </summary>
public sealed class ConfluenceConnector(AtlassianApi api, IOptions<SourcesOptions> options, WebPageExtractionGate gate) : ISourceConnector
{
    /// <summary>The most Confluence returns at once with their bodies.</summary>
    public const int MaxPagesBelow = 50;

    /// <summary>The most one answer may hold: fifty long pages.</summary>
    public const int MaxResponseBytes = 8_000_000;

    private readonly WebPageLimits _limits = WebPageLimits.From(options.Value.WebPage);

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (settings, invalid) = ConfluenceSettings.Parse(source.ConnectionConfig);
        if (settings is null)
            throw new SourceReadException(invalid!);

        var session = await api.SessionAsync(AtlassianProduct.Confluence, source.ProjectId, cancellationToken);
        if (settings.Host is not null && !settings.Host.Equals(session.Site.Host, StringComparison.OrdinalIgnoreCase))
            throw new SourceReadException($"That page is on {settings.Host}, but this project's Confluence account is for {session.Site.Host}.");

        var page = (await SearchAsync(session, $"id={settings.PageId}", 1, cancellationToken)).Pages.FirstOrDefault()
                   ?? throw new SourceReadException("Confluence has no page with that number, or this account can't open it.");
        if (!settings.Below)
            return ConnectorFetch.Content(page.Text, "text/markdown");

        var (below, more) = await SearchAsync(
            session, $"ancestor={settings.PageId} and type=page order by created desc", MaxPagesBelow, cancellationToken);
        var text = new StringBuilder(page.Text);
        foreach (var child in below.OrderBy(p => p.Item.Title, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Item.Key, StringComparer.Ordinal))
            text.Append("\n\n").Append(child.Text);
        if (more)
            text.Append($"\n\n[Arxtic read the newest {MaxPagesBelow} pages below this one; the rest are left out.]");
        return ConnectorFetch.Content(text.ToString(), "text/markdown", items: below.Select(p => p.Item).ToList());
    }

    public string? ValidateConfig(string? connectionConfig) => ConfluenceSettings.Parse(connectionConfig).Error;

    /// <summary>The site comes from the credential; a page's link only has to be on it.</summary>
    public string? Destination(string? connectionConfig) => null;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Confluence, "Confluence", ConnectorGroup.Docs, CredentialProvider: "confluence", CredentialNeed.Required, [CredentialKind.Token],
        [
            new ConfigField("page", "Page", ConfigFieldKind.Text, Required: true,
                Help: "The page's address from your browser, or its number. A space's home page works too.",
                Placeholder: "https://your-team.atlassian.net/wiki/spaces/…/pages/…", MaxLength: ConfluenceSettings.MaxPageChars),
            new ConfigField("below", "Also read the pages below it", ConfigFieldKind.Boolean, Required: false,
                Help: $"The newest {MaxPagesBelow}.")
        ],
        HookModes: [], AppHook: false, ListsItems: true, CheckInterval.Hourly, Available: true);

    private sealed record Page(string Text, SourceItem Item);

    private async Task<(List<Page> Pages, bool More)> SearchAsync(AtlassianSession session, string cql, int limit, CancellationToken ct)
    {
        var answer = await api.SendAsync(
            session, $"/content/search?cql={Uri.EscapeDataString(cql)}&expand=body.view,history&limit={limit}", body: null, MaxResponseBytes, Refusal, ct);
        if (!answer.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new SourceReadException("Confluence's answer has no pages. Check the site's kind (Cloud or Data Center).");

        var pages = new List<Page>();
        foreach (var result in results.EnumerateArray().Take(limit))
            pages.Add(await ReadAsync(session.Site, result, ct));
        return (pages, answer.TryGetProperty("_links", out var links) && links.ValueKind == JsonValueKind.Object && links.TryGetProperty("next", out _));
    }

    private async Task<Page> ReadAsync(AtlassianSite site, JsonElement page, CancellationToken ct)
    {
        if (String(page, "id") is not { Length: > 0 and <= 40 } id)
            throw new SourceReadException("Confluence's answer holds a page without a number.");
        var title = IssueText.OneLine(String(page, "title"));
        var url = $"{site.Url}{(site.Flavor == AtlassianFlavor.Cloud ? "/wiki" : "")}/pages/viewpage.action?pageId={Uri.EscapeDataString(id)}";
        var html = String(page, "body", "view", "value");
        var body = string.IsNullOrWhiteSpace(html)
            ? string.Empty
            : await WebPageExtractor.ExtractAsync(html, new Uri(url), "body", _limits, ct, gate.Slots);
        return new Page(
            $"# {title}\n\n{body}".TrimEnd(),
            new SourceItem($"confluence:{id}", title, IssueText.WebUrl(url), IssueText.ParseTime(String(page, "history", "createdDate")), IssueText.Item([], body)));
    }

    private static string? Refusal(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => "it couldn't look that page up.",
        HttpStatusCode.Forbidden => "this account can't search the site.",
        HttpStatusCode.NotFound => "the site has no page search at this address. Check the site's address and kind (Cloud or Data Center).",
        _ => null
    };

    private static string? String(JsonElement element, params ReadOnlySpan<string> path)
    {
        foreach (var key in path)
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out element))
                return null;
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }
}

/// <summary>
/// A Confluence source's settings (CONTRACTS C39.3), never secret: <c>{"page": "&lt;the page's address or number&gt;",
/// "below": true}</c>. Any other key is refused.
/// </summary>
/// <param name="Host">The address's host, which has to be the account's; null for a number alone.</param>
public sealed partial record ConfluenceSettings(string PageId, string? Host, bool Below)
{
    public const int MaxPageChars = 2000;

    private const string Shape = "A Confluence source needs a page: {\"page\": \"the page's address or number\", \"below\": true or false}.";

    private const string NoNumber =
        "That address doesn't hold the page's number. Open the page in Confluence and copy the address from your browser, or give the number alone.";

    /// <summary>
    /// The page's number in an address: <c>/pages/123/Title</c> (<c>/pages/edit-v2/123</c> while editing),
    /// <c>viewpage.action?pageId=123</c>, and a space's <c>?homepageId=123</c>.
    /// </summary>
    [GeneratedRegex(@"(?:/pages/(?:edit-v2/)?|[?&](?:pageId|homepageId)=)(\d{1,20})(?=$|[/?&#])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NumberInAddress();

    [GeneratedRegex(@"^\d{1,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    /// <summary>The settings in <paramref name="connectionConfig"/>, or why they can't be used.</summary>
    public static (ConfluenceSettings? Settings, string? Error) Parse(string? connectionConfig)
    {
        string? page = null;
        var below = false;
        try
        {
            using var document = JsonDocument.Parse(connectionConfig ?? string.Empty);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, Shape);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Name.ToLowerInvariant(), property.Value.ValueKind)
                {
                    case ("page", JsonValueKind.String):
                        page = property.Value.GetString()!.Trim();
                        break;
                    case ("below", JsonValueKind.True):
                        below = true;
                        break;
                    case ("below", JsonValueKind.False or JsonValueKind.Null):
                        break;
                    default:
                        return (null, Shape);
                }
            }
        }
        catch (JsonException)
        {
            return (null, Shape);
        }

        if (string.IsNullOrEmpty(page))
            return (null, Shape);
        if (page.Length > MaxPageChars)
            return (null, $"The page's address is at most {MaxPageChars} characters.");
        if (Number().IsMatch(page))
            return (new ConfluenceSettings(page, null, below), null);
        if (!Uri.TryCreate(page, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return (null, NoNumber);
        return NumberInAddress().Match(uri.PathAndQuery) is { Success: true } match
            ? (new ConfluenceSettings(match.Groups[1].Value, uri.Host, below), null)
            : (null, NoNumber);
    }
}
