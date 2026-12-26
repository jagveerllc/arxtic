using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// The proofs of the <c>postmark</c>, <c>mime</c> and <c>mailgun</c> formats (CONTRACTS C40.2). Comparisons are constant
/// time: over the SHA-256 digests of both values for secrets, and over the decoded bytes for signatures. Malformed
/// input answers false; nothing here throws.
/// </summary>
public static class InboundEmailAuth
{
    /// <summary>How far a Mailgun <c>timestamp</c> may be from now.</summary>
    public static readonly TimeSpan MailgunWindow = TimeSpan.FromMinutes(5);

    /// <summary>Longest Mailgun <c>token</c> taken (Mailgun's are 50 characters).</summary>
    public const int MaxMailgunTokenLength = 200;

    /// <summary>Postmark: HTTP Basic with the password <paramref name="secret"/>, any user name.</summary>
    public static bool Basic(IReadOnlyDictionary<string, string> headers, string? secret)
    {
        var password = string.Empty;
        if (Authorization(headers, "Basic") is { } encoded)
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                var colon = decoded.IndexOf(':');
                if (colon >= 0)
                    password = decoded[(colon + 1)..];
            }
            catch (FormatException)
            {
                // Not base64: compared as empty, which never matches.
            }
        }
        return SecretEquals(password, secret);
    }

    /// <summary>The <c>mime</c> format: <c>Authorization: Bearer &lt;secret&gt;</c>.</summary>
    public static bool Bearer(IReadOnlyDictionary<string, string> headers, string? secret) =>
        SecretEquals(Authorization(headers, "Bearer") ?? string.Empty, secret);

    /// <summary>
    /// Mailgun: <c>signature</c> is the hex HMAC-SHA256 of <c>timestamp + token</c> with the signing key, and
    /// <c>timestamp</c> is within <see cref="MailgunWindow"/> of <paramref name="now"/>. Returns the token, for the
    /// replay check, or null when the proof is wrong.
    /// </summary>
    public static string? Mailgun(IReadOnlyDictionary<string, string> fields, string? signingKey, DateTimeOffset now)
    {
        var timestamp = fields.GetValueOrDefault("timestamp")?.Trim() ?? string.Empty;
        var token = fields.GetValueOrDefault("token")?.Trim() ?? string.Empty;
        var signature = fields.GetValueOrDefault("signature")?.Trim() ?? string.Empty;
        var key = Encoding.UTF8.GetBytes(signingKey ?? string.Empty);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(timestamp + token));

        byte[] given;
        try
        {
            given = signature.Length == 64 ? Convert.FromHexString(signature) : new byte[expected.Length];
        }
        catch (FormatException)
        {
            given = new byte[expected.Length];
        }
        var valid = CryptographicOperations.FixedTimeEquals(given, expected) && signature.Length == 64;

        if (!valid || string.IsNullOrEmpty(signingKey) || token.Length is 0 or > MaxMailgunTokenLength
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > 32_503_680_000) // past year 3000: not a time
            return null;
        var sent = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return (now - sent).Duration() <= MailgunWindow ? token : null;
    }

    /// <summary>Constant time in both values; an unset secret never matches.</summary>
    public static bool SecretEquals(string given, string? secret)
    {
        var equal = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(given)),
            SHA256.HashData(Encoding.UTF8.GetBytes(secret ?? string.Empty)));
        return equal && !string.IsNullOrEmpty(secret);
    }

    private static string? Authorization(IReadOnlyDictionary<string, string> headers, string scheme)
    {
        if (!headers.TryGetValue("Authorization", out var value))
            return null;
        value = value.Trim();
        return value.Length > scheme.Length && value.StartsWith(scheme + " ", StringComparison.OrdinalIgnoreCase)
            ? value[(scheme.Length + 1)..].Trim()
            : null;
    }
}
