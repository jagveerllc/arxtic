using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Arxtic.Infrastructure.Connectors.Notion;

public enum NotionMode { Page, Database }

/// <summary>
/// A Notion source's settings (CONTRACTS C37.2), as <c>connectionConfig</c> holds them:
/// <c>{"page": "&lt;URL or ID&gt;"}</c> or
/// <c>{"database": "&lt;URL or ID&gt;", "filter": {…}, "sorts": […], "maxItems": 50}</c>, with an optional
/// <c>mode</c> (<c>page</c> or <c>database</c>) that the generic form adds and that must agree. IDs are 32 hex
/// characters, dashes optional, read from a URL's path (or a peek's <c>p</c>), never from a view's <c>v</c>.
/// <c>filter</c> and <c>sorts</c> are Notion's own JSON, passed through as data: only their size and depth are checked.
/// </summary>
public sealed partial record NotionSettings(NotionMode Mode, string Id, JsonObject? Filter, JsonArray? Sorts, int MaxItems)
{
    public const int DefaultMaxItems = 50;
    public const int MaxItemsLimit = 100;
    public const int MaxFilterBytes = 8 * 1024;
    public const int MaxFilterDepth = 10;
    public const int MaxReferenceChars = 2000;

    private static readonly HashSet<string> Keys = ["mode", "page", "database", "filter", "sorts", "maxItems"];

    [GeneratedRegex("([0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingId();

    /// <summary>The settings, or why they can't be used.</summary>
    public static (NotionSettings? Settings, string? Error) Parse(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return (null, "Give a Notion page or database.");
        JsonObject config;
        try
        {
            if (JsonNode.Parse(connectionConfig, documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) is not JsonObject parsed)
                return (null, "Notion settings are a JSON object.");
            config = parsed;
            _ = config.Count;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return (null, "Notion settings aren't valid JSON.");
        }

        if (config.Select(p => p.Key).FirstOrDefault(k => !Keys.Contains(k)) is { } unknown)
            return (null, $"Notion settings have no \"{Clip(unknown)}\" setting.");

        var page = Text(config, "page", out var pageError);
        var database = Text(config, "database", out var databaseError);
        if ((pageError ?? databaseError) is { } typeError)
            return (null, typeError);
        if ((page is null) == (database is null))
            return (null, "Give either a Notion page or a database, not both.");

        var mode = page is not null ? NotionMode.Page : NotionMode.Database;
        if (config["mode"] is { } modeNode)
        {
            var given = modeNode.GetValueKind() == JsonValueKind.String ? modeNode.GetValue<string>() : null;
            if (given is not ("page" or "database"))
                return (null, "mode is page or database.");
            if ((given == "page") != (mode == NotionMode.Page))
                return (null, given == "page" ? "Give the Notion page to read." : "Give the Notion database to read.");
        }

        var reference = (page ?? database)!;
        if (ParseId(reference) is not { } id)
            return (null, mode == NotionMode.Page
                ? "page is a Notion page's URL or its ID (32 hexadecimal characters)."
                : "database is a Notion database's URL or its ID (32 hexadecimal characters).");

        if (mode == NotionMode.Page)
        {
            foreach (var key in new[] { "filter", "sorts", "maxItems" })
                if (config.ContainsKey(key))
                    return (null, $"{key} applies only to a database.");
            return (new NotionSettings(mode, id, null, null, DefaultMaxItems), null);
        }

        JsonObject? filter = null;
        if (config["filter"] is { } filterNode)
        {
            if (filterNode is not JsonObject filterObject)
                return (null, "filter is a Notion filter object.");
            if (TooLarge(filterObject, "filter") is { } error)
                return (null, error);
            filter = filterObject.Count == 0 ? null : (JsonObject)filterObject.DeepClone();
        }
        JsonArray? sorts = null;
        if (config["sorts"] is { } sortsNode)
        {
            if (sortsNode is not JsonArray sortsArray)
                return (null, "sorts is a list of Notion sorts.");
            if (TooLarge(sortsArray, "sorts") is { } error)
                return (null, error);
            sorts = sortsArray.Count == 0 ? null : (JsonArray)sortsArray.DeepClone();
        }
        var maxItems = DefaultMaxItems;
        if (config["maxItems"] is { } maxNode)
        {
            if (maxNode.GetValueKind() != JsonValueKind.Number || !maxNode.AsValue().TryGetValue<int>(out maxItems)
                || maxItems is < 1 or > MaxItemsLimit)
                return (null, $"maxItems is a whole number from 1 to {MaxItemsLimit}.");
        }
        return (new NotionSettings(mode, id, filter, sorts, maxItems), null);
    }

    /// <summary>
    /// The page or database ID in <paramref name="reference"/>, as a lower-case UUID: a Notion URL (the last 32 hex
    /// characters of its path, or a peek's <c>p</c> parameter) or a bare ID, with or without dashes.
    /// </summary>
    public static string? ParseId(string? reference)
    {
        var text = reference?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxReferenceChars)
            return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            var peek = System.Web.HttpUtility.ParseQueryString(uri.Query)["p"];
            if (Normalize(peek) is { } peeked)
                return peeked;
            var segment = uri.AbsolutePath.TrimEnd('/');
            segment = segment[(segment.LastIndexOf('/') + 1)..];
            return TrailingId().Match(segment) is { Success: true } match ? Normalize(match.Value) : null;
        }
        return Normalize(text);
    }

    private static string? Normalize(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        var hex = id.Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 32 || !hex.All(char.IsAsciiHexDigit))
            return null;
        // The dashes must sit where a UUID has them, or not at all.
        if (id.Length != 32 && !Guid.TryParseExact(id, "D", out _))
            return null;
        return Guid.ParseExact(hex, "N").ToString("D");
    }

    private static string? Text(JsonObject config, string key, out string? error)
    {
        error = null;
        if (config[key] is not { } node)
            return null;
        if (node.GetValueKind() != JsonValueKind.String)
        {
            error = $"{key} is text: a Notion URL or ID.";
            return null;
        }
        var value = node.GetValue<string>().Trim();
        return value.Length == 0 ? null : value;
    }

    private static string? TooLarge(JsonNode node, string key)
    {
        if (Encoding.UTF8.GetByteCount(node.ToJsonString()) > MaxFilterBytes)
            return $"{key} is at most {MaxFilterBytes / 1024} KiB.";
        return Depth(node) > MaxFilterDepth ? $"{key} is at most {MaxFilterDepth} levels deep." : null;
    }

    /// <summary>Levels of objects and arrays: <c>{}</c> is 1, <c>{"and": [{}]}</c> is 3.</summary>
    private static int Depth(JsonNode? node) => node switch
    {
        JsonObject o => 1 + (o.Count == 0 ? 0 : o.Max(p => Depth(p.Value))),
        JsonArray a => 1 + (a.Count == 0 ? 0 : a.Max(Depth)),
        _ => 0
    };

    private static string Clip(string text) => text.Length <= 40 ? text : text[..40];
}
