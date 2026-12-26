using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// Token mode (CONTRACTS C34.3): the hook's secret, as <c>Authorization: Bearer &lt;secret&gt;</c>, as
/// <c>X-Arxtic-Hook-Token</c>, or in the path for senders that can only set a URL. There's no replay protection: a
/// replay only asks for another check, which check requests coalesce.
/// </summary>
public sealed class TokenHookVerifier : IHookVerifier
{
    public const string TokenHeader = "X-Arxtic-Hook-Token";

    public HookMode Mode => HookMode.Token;

    public HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret) =>
        HookSignatures.TokenMatches(Presented(request), secret) ? new HookVerdict(true, null) : HookVerdict.Invalid;

    /// <summary>The path's token, else the header, else a bearer token; null when there's none.</summary>
    internal static string? Presented(HookRequest request)
    {
        if (!string.IsNullOrEmpty(request.PathToken))
            return request.PathToken;
        if (request.Header(TokenHeader) is { Length: > 0 } header)
            return header.Trim();
        var authorization = request.Header("Authorization");
        const string bearer = "Bearer ";
        return authorization is not null && authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
            ? authorization[bearer.Length..].Trim()
            : null;
    }
}
