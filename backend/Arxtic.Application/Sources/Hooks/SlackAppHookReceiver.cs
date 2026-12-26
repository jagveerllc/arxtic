using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>What the Slack app's hook answers: <see cref="Answer"/>, or 200 with <see cref="Challenge"/> to a <c>url_verification</c>.</summary>
public sealed record SlackHookAnswer(HookAnswer Answer, string? Challenge = null);

/// <summary>
/// <c>POST /api/hooks/slack</c>, the Slack app's Events API endpoint (CONTRACTS C38.3). Live only while
/// <c>Sources:Slack:SigningSecret</c> is set and <c>Sources:Hooks:Enabled</c> is on; anything refused is C34.5's 404.
/// <list type="bullet">
/// <item>The proof: <c>X-Slack-Signature: v0=&lt;hex HMAC-SHA256(signing secret, "v0:" + X-Slack-Request-Timestamp +
/// ":" + raw body)&gt;</c>, compared in constant time, and the timestamp within <see cref="MaxAge"/> of now.</item>
/// <item><c>url_verification</c> answers its challenge, and only once the signature verifies.</item>
/// <item>The app-wide limit, then <c>event_id</c> is recorded (<c>hook_deliveries</c>, provider <c>slack-app</c>), so a
/// replay or one of Slack's retries (<c>X-Slack-Retry-Num</c>) of a delivery already seen asks for nothing. A delivery
/// refused for the limit isn't recorded, so Slack's retry of it is read.</item>
/// <item>An <c>event_callback</c> whose event is a <c>message</c> (any subtype: a new message, <c>message_changed</c>,
/// <c>message_deleted</c>, which the check then reads in full) in channel C of team T asks for a check of
/// each Slack source whose project's Slack account is team T (and works) and whose channel is C: its ID, or for a
/// <c>#name</c> the ID its last check resolved. Its workspace must allow hooks (<c>source_hooks</c>).</item>
/// <item>Everything else verified is accepted and asks for nothing.</item>
/// </list>
/// It never calls the model or Slack, only <see cref="ISourceCheckRequests"/>. Logs hold the event type, the outcome and
/// the time taken: never the signature, the secret or the body.
/// </summary>
public sealed partial class SlackAppHookReceiver(
    IOptions<SlackOptions> slack,
    IOptions<SourceHooksOptions> hooksOptions,
    ISourceHookStore hooks,
    IHookRateLimits limits,
    IProjectAccountRepository accounts,
    ISourceRepository sources,
    ISourceSnapshotRepository snapshots,
    HookWorkspaceGate workspaces,
    ISourceCheckRequests checks,
    TimeProvider time,
    ILogger<SlackAppHookReceiver> logger)
{
    public const string SignatureHeader = "X-Slack-Signature";
    public const string TimestampHeader = "X-Slack-Request-Timestamp";
    public const string RetryHeader = "X-Slack-Retry-Num";

    /// <summary><c>hook_deliveries.provider</c> for the app's deliveries.</summary>
    public const string DeliveryProvider = "slack-app";

    /// <summary>Verified deliveries per minute to the app's route, all teams together.</summary>
    public const int RequestsPerMinute = 600;

    /// <summary>The oldest (or furthest ahead) a request's timestamp may be.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,200}$", RegexOptions.CultureInvariant)]
    private static partial Regex Challenge();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,150}$", RegexOptions.CultureInvariant)]
    private static partial Regex EventId();

    [GeneratedRegex("^[TE][A-Z0-9]{2,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamId();

    public async Task<SlackHookAnswer> ReceiveAsync(HookRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        string type = "-", outcome;
        SlackHookAnswer answer;
        try
        {
            (answer, type, outcome) = await HandleAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError("The Slack app's hook failed: {Error}", ex.GetType().Name);
            (answer, outcome) = (new SlackHookAnswer(HookAnswer.Failed), "failed");
        }
        logger.LogInformation("Slack app hook ({Type}): {Outcome} in {Milliseconds} ms",
            type, outcome, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return answer;
    }

    /// <summary>
    /// Whether the request is signed with <paramref name="secret"/> and fresh: the HMAC is computed whatever the headers
    /// hold, then compared in constant time.
    /// </summary>
    public static bool Verify(HookRequest request, ReadOnlySpan<byte> secret, DateTimeOffset now)
    {
        var timestamp = request.Header(TimestampHeader)?.Trim() ?? string.Empty;
        var prefix = Encoding.UTF8.GetBytes($"v0:{timestamp}:");
        var signed = new byte[prefix.Length + request.Body.Length];
        prefix.CopyTo(signed, 0);
        request.Body.Span.CopyTo(signed.AsSpan(prefix.Length));
        var valid = HookSignatures.HmacSha256HexMatches(request.Header(SignatureHeader), "v0=", signed, secret);

        var fresh = timestamp.Length is > 0 and <= 12
                    && long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    && seconds <= 253_402_300_799
                    && (now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() <= MaxAge;
        return valid & fresh;
    }

    private async Task<(SlackHookAnswer, string, string)> HandleAsync(HookRequest request, CancellationToken ct)
    {
        var options = slack.Value;
        if (!options.HookConfigured || !hooksOptions.Value.Enabled)
            return (new(HookAnswer.NotFound), "-", "off");
        if (!Verify(request, Encoding.UTF8.GetBytes(options.SigningSecret!.Trim()), time.GetUtcNow()))
            return (new(HookAnswer.NotFound), "-", "refused");

        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 64 });
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (new(HookAnswer.Accepted), "-", "not JSON");
        }
        var type = String(payload, "type") ?? "-";
        if (type.Length > 40)
            type = type[..40];

        if (type == "url_verification")
            return String(payload, "challenge") is { } challenge && Challenge().IsMatch(challenge)
                ? (new(HookAnswer.Accepted, challenge), type, "challenge answered")
                : (new(HookAnswer.Accepted), type, "no challenge");

        // The limit comes before the event is recorded: Slack retries a 429, and the retry must not look like a replay.
        if (!limits.TryAcquire(DeliveryProvider, RequestsPerMinute, out var retryAfter))
            return (new(HookAnswer.TooMany(retryAfter)), type, "limited");

        var recorded = String(payload, "event_id") is { } eventId && EventId().IsMatch(eventId)
            ? SourceHookReceiver.DeliveryKey("app", eventId)
            : null;
        if (recorded is not null && !await hooks.TryRecordDeliveryAsync(DeliveryProvider, recorded, time.GetUtcNow().UtcDateTime, ct))
            return (new(HookAnswer.Accepted), type, request.Header(RetryHeader) is null ? "replayed" : "retry of a delivery seen");

        if (type != "event_callback" || String(payload, "team_id") is not { } team || !TeamId().IsMatch(team)
            || !payload.TryGetProperty("event", out var slackEvent) || String(slackEvent, "type") != "message"
            || String(slackEvent, "channel") is not { Length: > 0 and <= 30 } channel)
            return (new(HookAnswer.Accepted), type, "ignored");

        try
        {
            return (new(HookAnswer.Accepted), type, $"{await RequestChecksAsync(team, channel, ct)} check requests");
        }
        catch when (recorded is not null)
        {
            // Our own failure answers 500: the event is forgotten again, so Slack's retry isn't taken for one seen.
            await hooks.ForgetDeliveryAsync(DeliveryProvider, recorded, CancellationToken.None);
            throw;
        }
    }

    /// <summary>A check request for each Slack source that reads <paramref name="channel"/> through team <paramref name="team"/>.</summary>
    private async Task<int> RequestChecksAsync(string team, string channel, CancellationToken ct)
    {
        var requested = 0;
        foreach (var account in await accounts.ListByAccountAsync(ConnectorType.Slack, team, ct))
        {
            if (!account.Works(time.GetUtcNow()))
                continue;
            foreach (var source in await sources.ListByProjectAsync(account.OwnerId, ct))
            {
                if (SlackSourceSettings.Parse(source) is not { } settings)
                    continue;
                var read = settings.ChannelId
                           ?? settings.ResolvedChannel((await snapshots.GetLatestSucceededAsync(source.Id, ct))?.ETag);
                if (read != channel || !await workspaces.AllowsAsync(source, ct))
                    continue;
                await checks.RequestAsync(source.Id, TriggerType.Webhook, null, ct);
                requested++;
            }
        }
        return requested;
    }

    private static string? String(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
