using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// Jira mode (CONTRACTS C34.3, C39.1): <c>X-Hub-Signature: sha256=&lt;hex HMAC-SHA256(secret, raw body)&gt;</c>, signed
/// with Arxtic's secret pasted into the Jira webhook's Secret field, and <c>X-Atlassian-Webhook-Identifier</c> (the same
/// on Jira's retries) as the delivery key, so a replayed delivery asks for nothing. A path token is never accepted in
/// this mode. Jira's own JQL filter on the webhook decides which issues send one, so every verified event asks for a
/// check.
/// </summary>
public sealed class JiraHookVerifier : IHookVerifier
{
    public const string SignatureHeader = "X-Hub-Signature";
    public const string DeliveryHeader = "X-Atlassian-Webhook-Identifier";

    public HookMode Mode => HookMode.Jira;

    public HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret)
    {
        var signed = HookSignatures.HmacSha256HexMatches(request.Header(SignatureHeader), "sha256=", request.Body.Span, secret);
        if (!signed || request.PathToken is not null)
            return HookVerdict.Invalid;
        var delivery = request.Header(DeliveryHeader)?.Trim();
        return new HookVerdict(true, string.IsNullOrEmpty(delivery) ? null : delivery);
    }
}
