using Arxtic.Application.GitHub;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// GitHub mode (CONTRACTS C34.3): <c>X-Hub-Signature-256: sha256=&lt;hex HMAC-SHA256(secret, raw body)&gt;</c>, with
/// <c>X-GitHub-Delivery</c> as the delivery key, so a replayed delivery asks for nothing. A path token is never
/// accepted in this mode.
/// </summary>
public sealed class GitHubHookVerifier : IHookVerifier
{
    public const string SignatureHeader = "X-Hub-Signature-256";
    public const string DeliveryHeader = "X-GitHub-Delivery";
    public const string EventHeader = "X-GitHub-Event";

    public HookMode Mode => HookMode.GitHub;

    public HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret)
    {
        var signed = HookSignatures.HmacSha256HexMatches(request.Header(SignatureHeader), "sha256=", request.Body.Span, secret);
        if (!signed || request.PathToken is not null)
            return HookVerdict.Invalid;
        var delivery = request.Header(DeliveryHeader)?.Trim();
        return new HookVerdict(true, string.IsNullOrEmpty(delivery) ? null : delivery);
    }
}

/// <summary>
/// For a per-source hook in GitHub mode (C35.4): only a push or release that the source reads asks for a check. A
/// token source has no installation, so only the repository, the branch (or mode) and the <c>paths</c> rule apply.
/// </summary>
public sealed class GitHubHookEventFilter : IHookEventFilter
{
    public HookMode Mode => HookMode.GitHub;

    public bool Wants(Source source, HookRequest request) =>
        GitHubEvent.Parse(request.Header(GitHubHookVerifier.EventHeader), request.Body.Span) is { } gitHubEvent
        && GitHubSourceSettings.Parse(source) is { } settings
        && gitHubEvent.Concerns(settings);
}
