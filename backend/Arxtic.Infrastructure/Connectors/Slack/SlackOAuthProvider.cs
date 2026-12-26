using System.Text.Json;
using Arxtic.Application.Sources.Hooks;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Slack;

/// <summary>
/// "Add to Slack" (CONTRACTS C38.1), on only while <c>Sources:Slack:ClientId</c> and <c>ClientSecret</c> are set. The
/// account is the team, as for a pasted token. Without PKCE, which Slack allows only for apps set up for it. A refresh token
/// and an expiry come only with token rotation.
/// </summary>
public sealed class SlackOAuthProvider(OutboundHttp http, TimeProvider time, SlackApi api, IOptions<SlackOptions> options) : OAuthProvider(http, time)
{
    /// <summary>The bot scopes, as Slack writes them (comma-separated).</summary>
    public const string BotScopes = "channels:history,channels:read,groups:history,groups:read,users:read";

    public override string Id => "slack";

    public override string Name => "Slack";

    protected override string? ClientId => options.Value.ClientId?.Trim();

    protected override string? ClientSecret => options.Value.ClientSecret?.Trim();

    protected override string AuthorizeUrl => options.Value.Authorize;

    protected override string TokenUrl => $"{options.Value.Api}/oauth.v2.access";

    protected override string Scopes => BotScopes;

    protected override bool UsesPkce => false;

    protected override bool UsesBasicAuthentication => true;

    protected override bool Ends(string error) => error is "invalid_refresh_token" or "invalid_grant_type" or "token_revoked" or "token_expired";

    protected override OAuthTokens Read(JsonElement answer)
    {
        if (Text(answer, "token_type") != "bot")
            throw new OAuthRefusedException("Slack gave no bot token: install the app with its bot scopes.");
        var tokens = base.Read(answer);
        return tokens with { Scopes = tokens.Scopes?.Replace(',', ' ') };
    }

    public override Task<OutsideProfile> DescribeAsync(OAuthTokens tokens, CancellationToken ct) => api.DescribeAsync(tokens.AccessToken, ct);

    /// <summary>
    /// Slack takes only an access token that still works. With token rotation the stored one may be too old, so it gets a new
    /// one first.
    /// </summary>
    public override async Task RevokeAsync(OAuthTokens tokens, CancellationToken ct)
    {
        if (tokens.RefreshToken is { } refresh)
            tokens = await RefreshAsync(refresh, ct);
        await api.RevokeAsync(tokens.AccessToken, ct);
    }
}
