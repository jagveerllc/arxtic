using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// A Slack source's settings (CONTRACTS C38.2), as <c>connectionConfig</c> holds them:
/// <c>{"channel": "C0123ABCD", "windowDays": 7, "maxMessages": 200, "includeThreads": false, "includeBots": false}</c>.
/// <c>channel</c> is a channel's ID (public <c>C…</c> or private <c>G…</c>), a channel's link
/// (<c>https://…slack.com/archives/C0123ABCD</c>), or <c>#name</c>, which the connector resolves when it checks. The
/// defaults follow the owner's choice: the last 7 days, at most 200 messages, top-level messages only, no bots. The
/// Slack app's hook reads the same settings to match a source to an event's channel.
/// </summary>
public sealed partial record SlackSourceSettings(string? ChannelId, string? ChannelName, int WindowDays, int MaxMessages, bool IncludeThreads, bool IncludeBots)
{
    public const int DefaultWindowDays = 7;
    public const int MaxWindowDays = 30;
    public const int DefaultMaxMessages = 200;
    public const int MaxMessagesLimit = 1000;
    public const int MaxChannelChars = 300;

    /// <summary>The validator's prefix (<c>slack:&lt;channel&gt;:&lt;newest ts&gt;</c>).</summary>
    public const string ValidatorPrefix = "slack:";

    private static readonly HashSet<string> Keys = ["channel", "windowDays", "maxMessages", "includeThreads", "includeBots"];

    [GeneratedRegex("^[CG][A-Z0-9]{6,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelIdFormat();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNameFormat();

    /// <summary>The settings, or why they can't be used.</summary>
    public static (SlackSourceSettings? Settings, string? Error) Parse(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return (null, "Give the Slack channel to read.");
        JsonObject config;
        try
        {
            if (JsonNode.Parse(connectionConfig, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) is not JsonObject parsed)
                return (null, "Slack settings are a JSON object.");
            config = parsed;
            _ = config.Count;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return (null, "Slack settings aren't valid JSON.");
        }
        if (config.Select(p => p.Key).FirstOrDefault(k => !Keys.Contains(k)) is { } unknown)
            return (null, $"Slack settings have no \"{(unknown.Length <= 40 ? unknown : unknown[..40])}\" setting.");

        if (config["channel"] is not { } channelNode || channelNode.GetValueKind() != JsonValueKind.String
            || channelNode.GetValue<string>().Trim() is not { Length: > 0 and <= MaxChannelChars } channel)
            return (null, "Give the Slack channel to read: its ID, its link, or #name.");
        var (id, name) = ParseChannel(channel);
        if (id is null && name is null)
            return (null, "channel is a Slack channel's ID (C0123ABCD), its link, or #name in lower case.");

        if (Number(config, "windowDays", DefaultWindowDays, 1, MaxWindowDays) is not { } windowDays)
            return (null, $"windowDays is a whole number from 1 to {MaxWindowDays}.");
        if (Number(config, "maxMessages", DefaultMaxMessages, 1, MaxMessagesLimit) is not { } maxMessages)
            return (null, $"maxMessages is a whole number from 1 to {MaxMessagesLimit}.");
        if (Flag(config, "includeThreads") is not { } threads)
            return (null, "includeThreads is true or false.");
        if (Flag(config, "includeBots") is not { } bots)
            return (null, "includeBots is true or false.");
        return (new SlackSourceSettings(id, name, windowDays, maxMessages, threads, bots), null);
    }

    /// <summary>The settings of <paramref name="source"/> when it is a Slack source with usable settings, else null.</summary>
    public static SlackSourceSettings? Parse(Source source) =>
        source.ConnectorType == ConnectorType.Slack ? Parse(source.ConnectionConfig).Settings : null;

    /// <summary>
    /// The channel ID this source reads: its own, or for <c>#name</c> the one its last successful check resolved (kept
    /// in the validator <c>slack:&lt;channel&gt;:&lt;ts&gt;</c>); null when a name hasn't been resolved yet.
    /// </summary>
    public string? ResolvedChannel(string? lastValidator)
    {
        if (ChannelId is not null)
            return ChannelId;
        if (lastValidator is null || !lastValidator.StartsWith(ValidatorPrefix, StringComparison.Ordinal))
            return null;
        var rest = lastValidator[ValidatorPrefix.Length..];
        var colon = rest.IndexOf(':');
        var id = colon < 0 ? rest : rest[..colon];
        return ChannelIdFormat().IsMatch(id) ? id : null;
    }

    /// <summary>A channel ID, a link to one, or <c>#name</c>.</summary>
    private static (string? Id, string? Name) ParseChannel(string channel)
    {
        if (channel.StartsWith('#'))
            return ChannelNameFormat().IsMatch(channel[1..]) ? (null, channel[1..]) : (null, null);
        if (Uri.TryCreate(channel, UriKind.Absolute, out var uri) && uri.Scheme == "https")
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var archives = Array.IndexOf(segments, "archives");
            return archives >= 0 && archives + 1 < segments.Length && ChannelIdFormat().IsMatch(segments[archives + 1])
                ? (segments[archives + 1], null)
                : (null, null);
        }
        return ChannelIdFormat().IsMatch(channel) ? (channel, null) : (null, null);
    }

    private static int? Number(JsonObject config, string key, int fallback, int min, int max)
    {
        if (config[key] is not { } node)
            return fallback;
        return node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<int>(out var value) && value >= min && value <= max
            ? value
            : null;
    }

    private static bool? Flag(JsonObject config, string key) =>
        config[key] is not { } node ? false : node.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
}
