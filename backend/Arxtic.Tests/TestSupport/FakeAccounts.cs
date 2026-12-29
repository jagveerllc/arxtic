using System.Net;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Arxtic.Tests.TestSupport;

/// <summary>Accounts and its sign-in in memory, for the app's own clients. It grants all usage.</summary>
public sealed class FakeAccounts : HttpMessageHandler
{
    public const string Url = "https://account.example.com";
    public const string Issuer = "https://idp.example.com/realms/example";

    /// <summary>The settings that every installation needs.</summary>
    public static readonly IReadOnlyDictionary<string, string?> Settings = new Dictionary<string, string?>
    {
        ["App:PublicUrl"] = "https://arxtic.example.com",
        ["App:SigningSecret"] = Fakes.TestCredentials.Secret,
        ["Accounts:Url"] = Url,
        ["Accounts:ApiUrl"] = "http://accounts-api:8080",
        ["Accounts:Issuer"] = Issuer,
        ["Accounts:ClientSecret"] = "test"
    };

    /// <summary>What was asked of its service API, such as <c>POST /v1/usage/reservations</c>, with the body.</summary>
    public List<(string Line, JsonElement Body)> Requests { get; } = [];

    /// <summary>Each person's <c>workspaces</c> claim now, asked for when their API key is used.</summary>
    public Dictionary<string, string> Memberships { get; } = [];

    /// <summary>What it says about an assistant's token, or null for one that isn't valid.</summary>
    public Func<JsonElement, object?>? Connection { get; set; }

    /// <summary>What it says about an email: <c>queued</c>, <c>skipped</c> or, as refusals, <c>too-many-invitations</c> and <c>away</c>.</summary>
    public string Email { get; set; } = "queued";

    /// <summary>The people and Teams, by their workspace's ID, whose profile a moderator hid.</summary>
    public HashSet<string> Hidden { get; } = [];

    public Func<JsonElement, bool>? Independent { get; set; }

    /// <summary>It answers nothing but its sign-in.</summary>
    public bool Away { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        switch (path)
        {
            case "/realms/example/.well-known/openid-configuration":
                return Json(new { issuer = Issuer, jwks_uri = Issuer + "/certs", token_endpoint = Issuer + "/token" });
            case "/realms/example/certs":
                var key = OidcTestTokens.SigningKey.Rsa.ExportParameters(false);
                return Json(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = "RSA", use = "sig", alg = "RS256", kid = OidcTestTokens.SigningKey.KeyId,
                            n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent)
                        }
                    }
                });
            case "/realms/example/token":
                return Json(new { access_token = "service", expires_in = 300, token_type = "Bearer" });
        }

        var text = request.Content is null ? "null" : await request.Content.ReadAsStringAsync(cancellationToken);
        var body = JsonDocument.Parse(text.Length == 0 ? "null" : text).RootElement;
        lock (Requests)
            Requests.Add(($"{request.Method} {request.RequestUri.PathAndQuery}", body));
        if (Away)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        return path switch
        {
            "/v1/usage/reservations" => Json(new { reservationId = $"res_{Guid.NewGuid():N}", expiresAt = DateTimeOffset.UtcNow.AddMinutes(15) }),
            _ when path.EndsWith("/commit", StringComparison.Ordinal) => Json(new { chargedUsd = "0.01" }),
            _ when path.EndsWith("/release", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.NoContent),
            "/v1/emails" when Email == "away" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/v1/emails" => Json(new { status = Email }, HttpStatusCode.Accepted),
            "/v1/emails/invitations" => Email == "too-many-invitations"
                ? Json(new { code = Email, detail = "Too many invitations today." }, HttpStatusCode.TooManyRequests)
                : Json(new { status = Email }, HttpStatusCode.Accepted),
            "/v1/reports" => Json(new { id = "rep_1" }, HttpStatusCode.Created),
            "/v1/workspaces/independence" when Independent != null => Json(new { independent = Independent(body) }),
            "/v1/profiles" => Json(new
            {
                profiles = body.GetProperty("ids").EnumerateArray().Select(id => id.GetString()!).Select((id, i) => new
                {
                    id, kind = "team", handle = $"team-{i}", oldHandles = Array.Empty<string>(), links = Array.Empty<string>(), hidden = Hidden.Contains(id)
                })
            }),
            "/v1/oauth/introspect" => Json(Connection?.Invoke(body) ?? new { active = false }),
            _ when path.StartsWith("/v1/accounts/", StringComparison.Ordinal) => Memberships.TryGetValue(
                Uri.UnescapeDataString(path.Split('/')[3]), out var claim)
                ? Json(new { sub = Uri.UnescapeDataString(path.Split('/')[3]), workspaces = JsonDocument.Parse(claim).RootElement })
                : Json(new { code = "account-not-found" }, HttpStatusCode.NotFound),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };
}
