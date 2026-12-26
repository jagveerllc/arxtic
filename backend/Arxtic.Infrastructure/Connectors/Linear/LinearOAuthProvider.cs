using System.Text.Json;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>
/// "Sign in with Linear" (CONTRACTS C39.2), on only while <c>Sources:Linear:ClientId</c> and <c>ClientSecret</c> are set.
/// The account is the organization, as for an API key.
/// </summary>
public sealed class LinearOAuthProvider(OutboundHttp http, TimeProvider time, LinearApi api, IOptions<LinearOptions> options) : OAuthProvider(http, time)
{
    public override string Id => "linear";

    public override string Name => "Linear";

    protected override string? ClientId => options.Value.ClientId?.Trim();

    protected override string? ClientSecret => options.Value.ClientSecret?.Trim();

    protected override string AuthorizeUrl => options.Value.Authorize;

    protected override string TokenUrl => $"{options.Value.Api}/oauth/token";

    protected override string RevokeUrl => $"{options.Value.Api}/oauth/revoke";

    protected override string Scopes => "read";

    /// <summary>Linear writes <c>scope</c> as a text, or as a list for apps made before December 2023.</summary>
    protected override OAuthTokens Read(JsonElement answer) =>
        answer.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.Array
            ? base.Read(answer) with { Scopes = string.Join(' ', scope.EnumerateArray()) }
            : base.Read(answer);

    public override Task<OutsideProfile> DescribeAsync(OAuthTokens tokens, CancellationToken ct) =>
        api.ViewerAsync(LinearApi.Authorization(CredentialKind.OAuth, tokens.AccessToken), ct);

    /// <summary>Linear doesn't say whether one token ends the other, so both go back.</summary>
    public override async Task RevokeAsync(OAuthTokens tokens, CancellationToken ct)
    {
        await base.RevokeAsync(tokens, ct);
        if (tokens.RefreshToken is not null)
            await base.RevokeAsync(tokens with { RefreshToken = null }, ct);
    }
}
