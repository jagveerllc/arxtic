using System.Globalization;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Slack;

/// <summary>
/// A Slack channel's recent messages (CONTRACTS C38), through the project's Slack credential: a pasted bot token or the
/// app installed with "Add to Slack".
/// <list type="bullet">
/// <item><b>The channel</b> is the settings' ID, or <c>#name</c> found with <c>conversations.list</c> (public and private
/// channels the bot can see), cached for an hour.</item>
/// <item><b>The change signal</b> is the newest message: <c>conversations.history?limit=1</c> gives
/// <c>slack:&lt;channel&gt;:&lt;newest ts&gt;</c>, and the same one answers NotModified, unless the app's hook reported
/// a change (<see cref="ConnectorValidators.Hinted"/>: an edit or deletion of an older message, <c>message_changed</c>
/// or <c>message_deleted</c>, leaves the newest one as it was). With <c>includeThreads</c> a new reply doesn't move it
/// either. In both cases the channel is read and the content hash decides.</item>
/// <item><b>Otherwise</b> <c>conversations.history</c> from <c>windowDays</c> ago, 200 at a time, until
/// <c>maxMessages</c> are kept (at most <see cref="MaxHistoryPages"/> pages). Bot messages are dropped unless
/// <c>includeBots</c>, and so are subtypes other than thread broadcasts and file shares. With <c>includeThreads</c>,
/// <c>conversations.replies</c> reads each thread's replies (at most <see cref="MaxThreads"/> threads) within the same
/// cap.</item>
/// <item><b>The text</b>, newest first: <c>**&lt;display name&gt;** · &lt;UTC time&gt;: &lt;text&gt;</c>, mrkdwn as
/// Markdown, replies under their thread. Display names come from <c>users.info</c>, cached, never an email address.
/// <b>Items</b>: one per message, keyed <c>slack:&lt;channel&gt;:&lt;ts&gt;</c>, with its link in the workspace.</item>
/// <item>A refused token is refreshed once when it can be (an OAuth install with token rotation), else the credential
/// needs reconnecting. A refusal of the channel alone (<c>no_permission</c> and the like) fails only this check. Slack's
/// rate limit postpones the check. Errors never hold Slack's own text.</item>
/// </list>
/// </summary>
public sealed class SlackConnector(
    SlackApi api,
    SlackDirectory directory,
    ICredentialAccess credentials,
    IOptions<SourceHooksOptions> hooks,
    TimeProvider time,
    ILogger<SlackConnector> logger) : ISourceConnector
{
    private const string ProviderName = "Slack";

    /// <summary>Messages asked for per history or replies page (Slack recommends at most 200).</summary>
    public const int PageSize = 200;

    /// <summary>The most history pages one check reads, whatever is dropped.</summary>
    public const int MaxHistoryPages = 10;

    /// <summary>The most threads one check reads replies for.</summary>
    public const int MaxThreads = 50;

    /// <summary>The most people one check looks up by ID; others show by their user ID.</summary>
    public const int MaxPeopleLookups = 100;

    /// <summary>The most channel list pages read to find a <c>#name</c>.</summary>
    public const int MaxChannelPages = 10;

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (settings, invalid) = SlackSourceSettings.Parse(source.ConnectionConfig);
        if (settings is null)
            throw new SourceReadException(invalid!);

        var credential = await credentials.GetAsync(source.ProjectId, ConnectorType.Slack, cancellationToken);
        var session = new Session(api, credentials, credential);
        var team = credential.AccountId;
        var channel = settings.ChannelId ?? await ResolveAsync(session, team, settings.ChannelName!, cancellationToken);
        var label = settings.ChannelName is { } name ? $"#{name}" : channel;

        var latest = await session.CallAsync("conversations.history", [new("channel", channel), new("limit", "1")], label, cancellationToken);
        var newest = Messages(latest).Select(m => SlackApi.String(m, "ts")).FirstOrDefault(ts => ts is not null) ?? "";
        var validator = $"{SlackSourceSettings.ValidatorPrefix}{channel}:{newest}";
        // A reply in a thread, or an edit or deletion the hook reported, doesn't move the channel's newest message: then
        // the content hash decides.
        if (!settings.IncludeThreads && previous is { Hinted: false } && previous.ETag == validator)
            return ConnectorFetch.Unmodified(validator);

        var now = time.GetUtcNow();
        var oldest = (now - TimeSpan.FromDays(settings.WindowDays)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var messages = await HistoryAsync(session, channel, oldest, settings, label, cancellationToken);
        var replies = settings.IncludeThreads ? await RepliesAsync(session, channel, oldest, settings, messages, label, cancellationToken)
            : new Dictionary<string, List<JsonElement>>();

        var names = await NamesAsync(session, team, messages.Concat(replies.Values.SelectMany(r => r)), cancellationToken);
        var domain = SlackApi.String(credential.Settings, "teamDomain");

        var text = new StringBuilder();
        var items = new List<SourceItem>();
        foreach (var message in messages)
        {
            Append(message, "");
            if (replies.TryGetValue(SlackApi.String(message, "ts")!, out var thread))
                foreach (var reply in thread)
                    Append(reply, "  ↳ ");
        }
        void Append(JsonElement message, string indent)
        {
            var (author, body, plain, at) = Render(message, names);
            if (text.Length > 0)
                text.Append("\n\n");
            text.Append(indent).Append("**").Append(author.Replace("*", "\\*")).Append("** · ").Append(Time(at)).Append(": ")
                .Append(indent.Length == 0 ? body : body.Replace("\n", "\n" + new string(' ', indent.Length)));
            var ts = SlackApi.String(message, "ts")!;
            var title = SlackApi.OneLine(plain);
            items.Add(new SourceItem(
                $"slack:{channel}:{ts}",
                title.Length == 0 ? $"Message from {author}" : title.Length <= 80 ? title : title[..80].TrimEnd(),
                domain is null ? null : $"https://{domain}.slack.com/archives/{channel}/p{ts.Replace(".", "", StringComparison.Ordinal)}",
                at,
                $"{author}: {body}"));
        }

        logger.LogDebug("Slack source {SourceId}: {Messages} messages, {Threads} threads", source.Id, messages.Count, replies.Count);
        return ConnectorFetch.Content(
            items.Count == 0 ? $"No messages in {label} in the last {settings.WindowDays} days." : text.ToString(),
            "text/markdown", etag: validator, items: items);
    }

    public string? ValidateConfig(string? connectionConfig) => SlackSourceSettings.Parse(connectionConfig).Error;

    /// <summary>Slack's address is the server's, and the settings hold no secret.</summary>
    public string? Destination(string? connectionConfig) => null;

    public ConnectorDescriptor Describe() => new(
        ConnectorType.Slack, ProviderName, ConnectorGroup.Chat, CredentialProvider: "slack", CredentialNeed.Required,
        api.Options.Configured ? [CredentialKind.Token, CredentialKind.OAuth] : [CredentialKind.Token],
        [
            new ConfigField("channel", "Channel", ConfigFieldKind.Text, Required: true,
                Help: "The channel's ID (at the bottom of its details), its link, or #name. Invite the bot to it first.",
                Placeholder: "C0123ABCD or #general", MaxLength: SlackSourceSettings.MaxChannelChars),
            new ConfigField("windowDays", "Days to read", ConfigFieldKind.Number, Required: false,
                Help: $"The last {SlackSourceSettings.DefaultWindowDays} days when empty.", Min: 1, Max: SlackSourceSettings.MaxWindowDays),
            new ConfigField("maxMessages", "Most messages", ConfigFieldKind.Number, Required: false,
                Help: $"The newest first; {SlackSourceSettings.DefaultMaxMessages} when empty.", Min: 1, Max: SlackSourceSettings.MaxMessagesLimit),
            new ConfigField("includeThreads", "Include thread replies", ConfigFieldKind.Boolean, Required: false,
                Help: "Reads each thread's replies too: one more request per thread."),
            new ConfigField("includeBots", "Include bot messages", ConfigFieldKind.Boolean, Required: false)
        ],
        HookModes: [], AppHook: api.Options.HookConfigured && hooks.Value.Enabled, ListsItems: true, CheckInterval.Hourly,
        Available: true);

    // ---- Reading ----

    private async Task<string> ResolveAsync(Session session, string team, string name, CancellationToken ct)
    {
        if (directory.Channel(team, name) is { } cached)
            return cached;
        string? cursor = null;
        for (var page = 0; page < MaxChannelPages; page++)
        {
            var list = await session.CallAsync("conversations.list",
                [new("types", "public_channel,private_channel"), new("exclude_archived", "true"), new("limit", "200"), new("cursor", cursor)],
                $"#{name}", ct);
            if (list.TryGetProperty("channels", out var channels) && channels.ValueKind == JsonValueKind.Array)
                foreach (var channel in channels.EnumerateArray())
                    if (SlackApi.String(channel, "name") == name && SlackApi.String(channel, "id") is { Length: > 0 and <= 30 } id)
                    {
                        directory.RememberChannel(team, name, id);
                        return id;
                    }
            cursor = NextCursor(list);
            if (cursor is null)
                break;
        }
        throw new SourceReadException($"Slack has no channel #{name} that the bot can see: check the name, or invite the bot.");
    }

    private async Task<List<JsonElement>> HistoryAsync(
        Session session, string channel, string oldest, SlackSourceSettings settings, string label, CancellationToken ct)
    {
        var kept = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < MaxHistoryPages && kept.Count < settings.MaxMessages; page++)
        {
            var answer = await session.CallAsync("conversations.history",
                [new("channel", channel), new("oldest", oldest), new("limit", PageSize.ToString(CultureInfo.InvariantCulture)), new("cursor", cursor)],
                label, ct);
            kept.AddRange(Messages(answer).Where(m => Keeps(m, settings)).Take(settings.MaxMessages - kept.Count));
            cursor = NextCursor(answer);
            if (cursor is null)
                break;
        }
        return kept;
    }

    /// <summary>Each thread's replies (without its parent), oldest first, within the message cap.</summary>
    private async Task<Dictionary<string, List<JsonElement>>> RepliesAsync(
        Session session, string channel, string oldest, SlackSourceSettings settings, List<JsonElement> messages, string label, CancellationToken ct)
    {
        var threads = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var seen = messages.Select(m => SlackApi.String(m, "ts")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var room = settings.MaxMessages - messages.Count;
        foreach (var parent in messages)
        {
            if (room <= 0 || threads.Count >= MaxThreads)
                break;
            var ts = SlackApi.String(parent, "ts");
            if (ts is null || SlackApi.String(parent, "thread_ts") != ts
                || !parent.TryGetProperty("reply_count", out var count) || count.ValueKind != JsonValueKind.Number || count.GetInt32() <= 0)
                continue;
            var answer = await session.CallAsync("conversations.replies",
                [new("channel", channel), new("ts", ts), new("oldest", oldest), new("limit", PageSize.ToString(CultureInfo.InvariantCulture))],
                label, ct);
            var replies = Messages(answer)
                .Where(m => SlackApi.String(m, "ts") is { } reply && reply != ts && !seen.Contains(reply) && Keeps(m, settings))
                .Take(room)
                .ToList();
            threads[ts] = replies;
            room -= replies.Count;
        }
        return threads;
    }

    /// <summary>Who wrote each message and who it mentions, by display name: cached, else <c>users.info</c>, at most <see cref="MaxPeopleLookups"/>.</summary>
    private async Task<Dictionary<string, string>> NamesAsync(Session session, string team, IEnumerable<JsonElement> messages, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var lookups = 0;
        var people = messages
            .SelectMany(m => new[] { SlackApi.String(m, "user") }.Concat(SlackMarkdown.Mentions(SlackApi.String(m, "text"))))
            .OfType<string>()
            .Where(id => id.Length is > 0 and <= 30)
            .Distinct(StringComparer.Ordinal);
        foreach (var person in people)
        {
            if (directory.Person(team, person) is { } cached)
            {
                names[person] = cached;
                continue;
            }
            if (lookups++ >= MaxPeopleLookups)
                continue;
            try
            {
                var answer = await session.CallAsync("users.info", [new("user", person)], "users", ct);
                if (answer.TryGetProperty("user", out var user) && DisplayName(user) is { } name)
                {
                    names[person] = name;
                    directory.RememberPerson(team, person, name);
                }
            }
            catch (SlackApiException refused) when (refused.Refusal is SlackRefusal.Other or SlackRefusal.MissingScope or SlackRefusal.NoAccess)
            {
                // users_not_found, no users:read, or a person the app may not look up: the message shows the user's ID.
            }
        }
        return names;
    }

    /// <summary>A person's display name, else real name, else handle; never an email address.</summary>
    internal static string? DisplayName(JsonElement user)
    {
        var profile = user.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        foreach (var candidate in new[]
                 {
                     SlackApi.String(profile, "display_name"), SlackApi.String(profile, "real_name"),
                     SlackApi.String(user, "real_name"), SlackApi.String(user, "name")
                 })
        {
            var name = SlackApi.OneLine(candidate);
            if (name.Length > 0 && !name.Contains('@'))
                return name.Length <= 80 ? name : name[..80].TrimEnd();
        }
        return null;
    }

    /// <summary>
    /// Whether a message is read: people's messages, thread broadcasts and file shares; bots' only with
    /// <c>includeBots</c>; never joins, topic changes and other subtypes.
    /// </summary>
    private static bool Keeps(JsonElement message, SlackSourceSettings settings)
    {
        if (SlackApi.String(message, "ts") is not { Length: > 0 and <= 40 })
            return false;
        var subtype = SlackApi.String(message, "subtype");
        var bot = subtype == "bot_message" || (message.TryGetProperty("bot_id", out var b) && b.ValueKind == JsonValueKind.String);
        if (bot)
            return settings.IncludeBots && subtype is null or "bot_message" or "thread_broadcast" or "file_share";
        return subtype is null or "thread_broadcast" or "file_share";
    }

    private static (string Author, string Body, string Plain, DateTimeOffset? At) Render(JsonElement message, IReadOnlyDictionary<string, string> names)
    {
        var user = SlackApi.String(message, "user");
        var author = user is not null && names.TryGetValue(user, out var known) ? known
            : message.TryGetProperty("bot_profile", out var profile) && SlackApi.String(profile, "name") is { Length: > 0 } botName ? SlackApi.OneLine(botName)
            : SlackApi.String(message, "username") is { Length: > 0 } username && !username.Contains('@') ? SlackApi.OneLine(username)
            : user ?? "A bot";
        var text = SlackApi.String(message, "text");
        var body = SlackMarkdown.ToMarkdown(text, id => names.GetValueOrDefault(id)).Trim();
        var plain = SlackMarkdown.ToPlainText(text, id => names.GetValueOrDefault(id)).Trim();
        if (message.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            foreach (var file in files.EnumerateArray())
                if ((SlackApi.String(file, "name") ?? SlackApi.String(file, "title")) is { Length: > 0 } fileName)
                {
                    var note = $"(file: {SlackApi.OneLine(fileName)})";
                    body += (body.Length == 0 ? "" : " ") + note;
                    plain += (plain.Length == 0 ? "" : " ") + note;
                }
        return (author, body, plain, Ts(SlackApi.String(message, "ts")));
    }

    private static DateTimeOffset? Ts(string? ts) =>
        decimal.TryParse(ts, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 253_402_300_799m
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
            : null;

    private static string Time(DateTimeOffset? at) =>
        at is { } value ? value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : "unknown time";

    private static IEnumerable<JsonElement> Messages(JsonElement answer) =>
        answer.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array
            ? messages.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object).ToList()
            : throw new SourceReadException("Slack's answer has no messages list.");

    private static string? NextCursor(JsonElement answer) =>
        answer.TryGetProperty("response_metadata", out var metadata) && SlackApi.String(metadata, "next_cursor") is { Length: > 0 and <= 500 } cursor
            ? cursor
            : null;

    /// <summary>One fetch's account. A refused token is renewed, or the account has to be connected again.</summary>
    private sealed class Session(SlackApi api, ICredentialAccess credentials, ConnectorCredential credential)
    {
        private ConnectorCredential _credential = credential;

        /// <param name="label">The channel as people know it, for messages.</param>
        public async Task<JsonElement> CallAsync(string method, IEnumerable<KeyValuePair<string, string?>> query, string label, CancellationToken ct)
        {
            var parameters = query.ToList();
            while (true)
            {
                try
                {
                    return await api.CallAsync(_credential.AccessToken, method, parameters, ct);
                }
                catch (SlackApiException refused) when (refused.Refusal == SlackRefusal.Unauthorized)
                {
                    _credential = await credentials.RenewAsync(_credential, ct);
                }
                catch (SlackApiException refused) when (refused.Refusal == SlackRefusal.RateLimited)
                {
                    throw SourceBusyException.RateLimited(ProviderName, refused.Wait);
                }
                catch (SlackApiException refused) when (method != "users.info")
                {
                    throw new SourceReadException(refused.Refusal switch
                    {
                        SlackRefusal.ChannelNotFound => $"Slack answered channel_not_found: {label} is gone, or the bot can't see it.",
                        SlackRefusal.NotInChannel => $"Invite the Slack bot to {label} (Slack answered not_in_channel).",
                        SlackRefusal.NoAccess =>
                            $"Slack refused access to {label} ({refused.Error}): invite the bot to it, and check that the app may read it.",
                        SlackRefusal.MissingScope =>
                            "The Slack token lacks a scope Arxtic needs (missing_scope): channels:history, channels:read, groups:history, groups:read and users:read.",
                        _ => refused.Message
                    });
                }
            }
        }
    }
}
