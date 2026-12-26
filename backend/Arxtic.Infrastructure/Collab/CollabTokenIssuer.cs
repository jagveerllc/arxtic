using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Collab;

/// <summary>
/// Signs collab tokens (CONTRACTS C6): a compact JWT, HS256 over the UTF-8 bytes of <c>Collab:TokenSecret</c>, with
/// <c>iss</c> <c>arxtic-api</c>, <c>aud</c> <c>arxtic-collab</c>, the user (<c>sub</c>, <c>name</c>,
/// <c>color</c>), the document (<c>doc</c>, <c>ws</c>), the access (<c>acc</c>) and a 15-minute lifetime.
/// <c>iat_ms</c> is the issue time in milliseconds, which the collab service compares with the time of a revocation.
/// A guest's token also carries <c>gst: true</c> (C17), which the collab service copies into their presence.
/// </summary>
public sealed class CollabTokenIssuer(IOptions<CollabOptions> options, TimeProvider time) : ICollabTokenIssuer
{
    public const string Issuer = "arxtic-api";
    public const string Audience = "arxtic-collab";

    /// <summary>
    /// The caret and name label of a person, who keeps theirs across documents and sessions. The label's near-black
    /// text (editor.css) needs 4.5:1 on each.
    /// </summary>
    private static readonly string[] Colors =
    [
        "#f43f5e", "#ec4899", "#d946ef", "#a78bfa", "#818cf8", "#3b82f6",
        "#0284c7", "#0d9488", "#059669", "#65a30d", "#ca8a04", "#ea580c"
    ];

    private static readonly byte[] Header = Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}""");

    public IssuedCollabToken Issue(CollabTokenSubject subject)
    {
        var secret = options.Value.TokenSecret;
        if (string.IsNullOrWhiteSpace(secret))
            throw CollabUnavailableException.NotConfigured("Collab:TokenSecret");

        var issuedAt = subject.IssuedAt ?? time.GetUtcNow();
        var expiresAt = issuedAt + ICollabTokenIssuer.Lifetime;
        var claims = new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["sub"] = subject.UserId.ToString(),
            ["doc"] = subject.DocumentId.ToString(),
            ["ws"] = subject.WorkspaceId.ToString(),
            ["acc"] = subject.Access switch
            {
                DocumentAccessLevel.Edit => "edit",
                DocumentAccessLevel.Suggest => "suggest",
                DocumentAccessLevel.Comment => "comment",
                _ => "view"
            },
            ["name"] = subject.Name,
            ["color"] = ColorFor(subject.UserId),
            ["iat"] = issuedAt.ToUnixTimeSeconds(),
            ["iat_ms"] = issuedAt.ToUnixTimeMilliseconds(),
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N")
        };
        if (subject.Guest)
            claims["gst"] = true;
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims);

        var signingInput = $"{Base64Url.EncodeToString(Header)}.{Base64Url.EncodeToString(payload)}";
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(signingInput));
        return new IssuedCollabToken($"{signingInput}.{Base64Url.EncodeToString(signature)}", DateTimeOffset.FromUnixTimeSeconds(expiresAt.ToUnixTimeSeconds()));
    }

    /// <summary>The user's caret and avatar color: the same for a user everywhere.</summary>
    public static string ColorFor(Guid userId)
    {
        var hash = SHA256.HashData(userId.ToByteArray());
        return Colors[BitConverter.ToUInt32(hash, 0) % (uint)Colors.Length];
    }
}
