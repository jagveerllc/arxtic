using System.Text.Json;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// Linear mode (CONTRACTS C34.3, C39.2): <c>Linear-Signature: &lt;hex HMAC-SHA256(Linear's signing secret, raw
/// body)&gt;</c>, with no prefix, and the body's <c>webhookTimestamp</c> (Unix milliseconds) within
/// <see cref="MaxClockSkew"/> of when the request arrived, either way, as Linear's docs advise against replays.
/// <c>Linear-Delivery</c> (a UUID per delivery) is the delivery key, so a replayed delivery asks for nothing. The secret
/// is Linear's own, pasted when the hook is turned on. A path token is never accepted in this mode.
/// </summary>
public sealed class LinearHookVerifier : IHookVerifier
{
    public const string SignatureHeader = "Linear-Signature";
    public const string DeliveryHeader = "Linear-Delivery";

    /// <summary>How far <c>webhookTimestamp</c> may be from the time the request arrived.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(60);

    /// <summary>The deepest nesting read in a body; Linear's payloads are far shallower.</summary>
    private const int MaxJsonDepth = 64;

    public HookMode Mode => HookMode.Linear;

    public HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret)
    {
        // The HMAC is computed whatever the rest holds, so the time taken never depends on the timestamp.
        var signed = HookSignatures.HmacSha256HexMatches(request.Header(SignatureHeader), string.Empty, request.Body.Span, secret);
        var fresh = TimestampOf(request.Body) is { } sent && (request.ReceivedAt - sent).Duration() <= MaxClockSkew;
        if (!(signed & fresh) || request.PathToken is not null)
            return HookVerdict.Invalid;
        var delivery = request.Header(DeliveryHeader)?.Trim();
        return new HookVerdict(true, string.IsNullOrEmpty(delivery) ? null : delivery);
    }

    /// <summary>The body's top-level <c>webhookTimestamp</c>, or null when the body isn't a JSON object holding one.</summary>
    internal static DateTimeOffset? TimestampOf(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("webhookTimestamp", out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt64(out var milliseconds)
                || milliseconds is < 0 or > 253_402_300_799_999)
                return null;
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
