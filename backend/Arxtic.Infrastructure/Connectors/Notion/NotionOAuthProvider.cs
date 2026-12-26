using System.Text;
using System.Text.Json;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>
/// Notion's sign-in for a public integration (CONTRACTS C37.1), on only while <c>Sources:Notion:ClientId</c> and
/// <c>ClientSecret</c> are set. The account is the workspace, as for a pasted token. Notion documents no PKCE and gives no
/// expiry: a refresh token is used after a 401.
/// </summary>
public sealed class NotionOAuthProvider(OutboundHttp http, TimeProvider time, NotionApi api, IOptions<NotionOptions> options) : OAuthProvider(http, time)
{
    public override string Id => "notion";

    public override string Name => "Notion";

    protected override string? ClientId => options.Value.ClientId?.Trim();

    protected override string? ClientSecret => options.Value.ClientSecret?.Trim();

    protected override string AuthorizeUrl => options.Value.Authorize;

    protected override string TokenUrl => $"{options.Value.Api}/v1/oauth/token";

    protected override string RevokeUrl => $"{options.Value.Api}/v1/oauth/revoke";

    protected override IEnumerable<KeyValuePair<string, string>> AuthorizeParameters => [new("owner", "user")];

    protected override bool UsesPkce => false;

    protected override bool UsesBasicAuthentication => true;

    protected override IEnumerable<KeyValuePair<string, string>> Headers => [new("Notion-Version", options.Value.ApiVersion)];

    protected override HttpContent Body(IReadOnlyDictionary<string, string> fields) =>
        new StringContent(JsonSerializer.Serialize(fields), Encoding.UTF8, "application/json");

    public override Task<OutsideProfile> DescribeAsync(OAuthTokens tokens, CancellationToken ct) =>
        api.DescribeAsync(tokens.AccessToken, NotionApi.PaceKeyOf(tokens.AccessToken), ct);

    /// <summary>Notion documents this for an access token only.</summary>
    public override Task RevokeAsync(OAuthTokens tokens, CancellationToken ct) => base.RevokeAsync(tokens with { RefreshToken = null }, ct);
}
