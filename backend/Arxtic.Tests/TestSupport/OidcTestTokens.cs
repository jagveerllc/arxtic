using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Arxtic.Tests.TestSupport;

/// <summary>Access tokens as Accounts' sign-in makes them, signed with the key that <see cref="FakeAccounts"/> publishes.</summary>
public static class OidcTestTokens
{
    public static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test-key" };

    /// <summary>
    /// An access token for <paramref name="sub"/>. <paramref name="workspacesJson"/> becomes the <c>workspaces</c>
    /// claim (raw JSON, any shape); null leaves the claim out, as before Accounts has written it.
    /// </summary>
    /// <param name="emailVerified">Adds <c>email_verified: true</c>, as Accounts sends for a confirmed address.</param>
    public static string Token(string sub, string? workspacesJson = "[]", DateTime? issuedAt = null, string? name = null, bool emailVerified = false, string? email = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["typ"] = "Bearer",
            ["azp"] = "arxtic",
            ["name"] = name ?? sub,
            ["email"] = email ?? $"{sub.Replace('|', '.')}@example.com"
        };
        if (emailVerified)
            claims["email_verified"] = true;
        if (workspacesJson is not null)
        {
            using var document = JsonDocument.Parse(workspacesJson);
            claims["workspaces"] = document.RootElement.Clone();
        }

        var issued = issuedAt ?? DateTime.UtcNow.AddSeconds(-5);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = FakeAccounts.Issuer,
            Audience = "arxtic",
            Claims = claims,
            IssuedAt = issued,
            NotBefore = issued.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256)
        });
    }

    public static HttpClient Client(ArxticApiFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
