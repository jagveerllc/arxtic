using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Slack;

/// <summary>Why Slack refused a call.</summary>
/// <remarks><see cref="NoAccess"/>: the token is fine, but Slack refuses this request (a conversation the app may not
/// read); reconnecting doesn't change that.</remarks>
public enum SlackRefusal { Unauthorized, RateLimited, ChannelNotFound, NotInChannel, MissingScope, NoAccess, Other }

/// <summary>
/// Slack refused a call (an HTTP error, or <c>ok: false</c>). <see cref="Exception.Message"/> names only Slack's error
/// code or the status, never its own text; a connector says what it means for the source (C31.5).
/// </summary>
public sealed class SlackApiException(SlackRefusal refusal, string? code, int status, TimeSpan? retryAfter = null)
    : SourceReadException(code is null ? $"Slack answered {status}." : $"Slack answered {code}.")
{
    public SlackRefusal Refusal { get; } = refusal;

    /// <summary>Slack's own error code.</summary>
    public string? Error { get; } = code;

    public TimeSpan? Wait { get; } = retryAfter;
}

/// <summary>
/// Slack's Web API (CONTRACTS C38) through <see cref="OutboundHttp"/>: <c>GET {ApiBaseUrl}/&lt;method&gt;?…</c> with the
/// bot token as <c>Bearer</c> on the first hop only (never in the query), 30 s and 1.5 MB per request. Slack answers
/// most refusals with 200 and <c>ok: false</c>: <c>invalid_auth</c>, <c>token_revoked</c> and the like are
/// <see cref="SlackRefusal.Unauthorized"/>; <c>no_permission</c>, <c>access_denied</c> and the other access refusals of
/// Slack's error lists are <see cref="SlackRefusal.NoAccess"/>; <c>ratelimited</c> or a 429 is
/// <see cref="SlackRefusal.RateLimited"/>, with <c>Retry-After</c>.
/// </summary>
public sealed partial class SlackApi(OutboundHttp http, IOptions<SlackOptions> options)
{
    public const int MaxResponseBytes = SourceRequests.MaxBytes;

    private static readonly HashSet<string> Unauthorized =
        ["invalid_auth", "not_authed", "token_revoked", "token_expired", "account_inactive", "two_factor_setup_required"];

    /// <summary>Refusals of one request, not of the token (conversations.history's error list).</summary>
    private static readonly HashSet<string> NoAccess =
        ["no_permission", "access_denied", "channel_is_limited_access", "team_access_not_granted", "restricted_action", "ekm_access_denied"];

    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 64 };

    [GeneratedRegex("^[a-z0-9_]{1,60}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCode();

    public SlackOptions Options { get; } = options.Value;

    /// <summary>Calls <paramref name="method"/> (<c>conversations.history</c>) with <paramref name="query"/>; answers the whole answer.</summary>
    public async Task<JsonElement> CallAsync(string token, string method, IEnumerable<KeyValuePair<string, string?>> query, CancellationToken ct)
    {
        var parameters = string.Join('&', query.Where(p => p.Value is not null)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
        var response = await http.SendAsync(new OutboundRequest($"{Options.Api}/{method}" + (parameters.Length == 0 ? "" : "?" + parameters))
        {
            Headers = [Bearer(token), new("Accept", "application/json")],
            Timeout = SourceRequests.ProviderTimeout,
            MaxBytes = MaxResponseBytes
        }, ct);
        return await ReadAsync(response, ct);
    }

    /// <summary>
    /// The team behind a bot token (<c>auth.test</c>): its ID as the account, "Slack (team)" as the label, and
    /// <c>{teamDomain, botUserId}</c>. A token that isn't a bot's (no <c>bot_id</c>) is refused.
    /// </summary>
    public async Task<OutsideProfile> DescribeAsync(string token, CancellationToken ct)
    {
        var answer = await CallAsync(token, "auth.test", [], ct);
        var team = String(answer, "team_id")?.Trim();
        if (string.IsNullOrEmpty(team) || team.Length > 200)
            throw new SourceReadException("Slack's answer names no team for this token.");
        if (String(answer, "bot_id") is not { Length: > 0 })
            throw new CredentialRejectedException(ConnectorType.Slack, "this is a user token; paste the app's bot token (xoxb-)");

        var name = OneLine(String(answer, "team"));
        name = string.IsNullOrEmpty(name) ? null : TextCut.Prefix(name, 100).TrimEnd();
        var metadata = new Dictionary<string, string>();
        if (TeamDomain(String(answer, "url")) is { } domain)
            metadata["teamDomain"] = domain;
        if (String(answer, "user_id") is { Length: > 0 and <= 40 } botUser)
            metadata["botUserId"] = botUser;
        return new OutsideProfile(team, name is null ? "Slack" : $"Slack ({name})", JsonSerializer.Serialize(metadata));
    }

    /// <summary>
    /// <c>auth.revoke</c> with <paramref name="token"/> as its own bearer. Throws on anything but <c>ok: true</c>; the
    /// caller decides whether a revocation may happen at all.
    /// </summary>
    public async Task RevokeAsync(string token, CancellationToken ct)
    {
        var response = await http.SendAsync(new OutboundRequest($"{Options.Api}/auth.revoke", HttpMethod.Post)
        {
            Content = new FormUrlEncodedContent([]),
            Headers = [Bearer(token), new("Accept", "application/json")],
            Timeout = SourceRequests.ProviderTimeout,
            MaxBytes = 64 * 1024
        }, ct);
        await ReadAsync(response, ct);
    }

    /// <summary>The workspace's subdomain from <c>auth.test</c>'s <c>url</c> (<c>https://acme.slack.com/</c> is <c>acme</c>).</summary>
    internal static string? TeamDomain(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            return null;
        var host = uri.IdnHost.ToLowerInvariant();
        if (!host.EndsWith(".slack.com", StringComparison.Ordinal))
            return null;
        var label = host[..host.IndexOf('.')];
        return label.Length is > 0 and <= 63 && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? label : null;
    }

    private static async Task<JsonElement> ReadAsync(OutboundResponse response, CancellationToken ct)
    {
        var status = (int)response.Status;
        if (response.Status == HttpStatusCode.TooManyRequests)
            throw new SlackApiException(SlackRefusal.RateLimited, "ratelimited", status, response.RetryAfter);

        JsonElement answer = default;
        var parsed = false;
        try
        {
            using var document = JsonDocument.Parse(response.Body, ReadOptions);
            answer = document.RootElement.Clone();
            parsed = answer.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            // Judged below.
        }

        if (parsed && answer.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && response.IsSuccess)
            return answer;
        var code = parsed && String(answer, "error") is { } error && ErrorCode().IsMatch(error) ? error : null;
        if (code is null && response.IsSuccess)
            throw new SourceReadException("Slack answered with something other than a Web API answer.");
        var refusal = code switch
        {
            "ratelimited" => SlackRefusal.RateLimited,
            "channel_not_found" => SlackRefusal.ChannelNotFound,
            "not_in_channel" => SlackRefusal.NotInChannel,
            "missing_scope" => SlackRefusal.MissingScope,
            { } known when Unauthorized.Contains(known) => SlackRefusal.Unauthorized,
            { } known when NoAccess.Contains(known) => SlackRefusal.NoAccess,
            _ => status == 401 ? SlackRefusal.Unauthorized : SlackRefusal.Other
        };
        throw new SlackApiException(refusal, code, status, response.RetryAfter);
    }

    private static KeyValuePair<string, string> Bearer(string token) =>
        new("Authorization", new AuthenticationHeaderValue("Bearer", token).ToString());

    internal static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>One line: control characters and line breaks become spaces, runs of spaces one.</summary>
    internal static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space)
                builder.Append(' ');
            space = false;
            builder.Append(c);
        }
        return builder.ToString();
    }
}

/// <summary>
/// Names Slack gives by ID, cached for <see cref="Lifetime"/> in this process (CONTRACTS C38.2): channels by name, per
/// team (from <c>conversations.list</c>), and people's display names, per team (from <c>users.info</c>). Never an email
/// address. At most <see cref="MaxEntries"/> of each; expired entries go first when it's full.
/// </summary>
public sealed class SlackDirectory(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    public const int MaxEntries = 20_000;

    private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> _channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> _people = new(StringComparer.Ordinal);

    public string? Channel(string team, string name) => Get(_channels, $"{team}/{name}");

    public void RememberChannel(string team, string name, string id) => Set(_channels, $"{team}/{name}", id);

    public string? Person(string team, string user) => Get(_people, $"{team}/{user}");

    public void RememberPerson(string team, string user, string name) => Set(_people, $"{team}/{user}", name);

    private string? Get(ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> cache, string key) =>
        cache.TryGetValue(key, out var entry) && entry.Until > time.GetUtcNow() ? entry.Value : null;

    private void Set(ConcurrentDictionary<string, (string Value, DateTimeOffset Until)> cache, string key, string value)
    {
        var now = time.GetUtcNow();
        if (cache.Count >= MaxEntries)
        {
            foreach (var (stale, entry) in cache)
                if (entry.Until <= now)
                    cache.TryRemove(stale, out _);
            if (cache.Count >= MaxEntries)
                cache.Clear();
        }
        cache[key] = (value, now + Lifetime);
    }
}
