using System.Security.Cryptography;
using System.Text;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// An anonymous hook request as a verifier sees it (CONTRACTS C34.3): its headers (looked up case-insensitively), the
/// raw body (signatures are over these bytes), the token from the path (<c>/api/hooks/s/{hookId}/{token}</c>), and when
/// it arrived.
/// </summary>
public sealed record HookRequest(IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Body,
    string? PathToken, DateTimeOffset ReceivedAt)
{
    /// <summary>The header's value, or null. <see cref="Headers"/> should compare names case-insensitively.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// A verifier's answer. <paramref name="DeliveryKey"/> is the provider's delivery ID (<c>X-GitHub-Delivery</c>, ...)
/// when it has one, so a replay is recognised.
/// </summary>
public sealed record HookVerdict(bool Valid, string? DeliveryKey)
{
    public static HookVerdict Invalid { get; } = new(false, null);
}

/// <summary>Checks one mode's proof against a hook's secret (C34.3). Each verifier accepts only its own mode.</summary>
public interface IHookVerifier
{
    HookMode Mode { get; }

    /// <summary>Constant time in the secret. Malformed input answers invalid; it never throws.</summary>
    HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret);
}

/// <summary>A mode that can tell an irrelevant event: a push to another branch asks for no check.</summary>
public interface IHookEventFilter
{
    HookMode Mode { get; }

    bool Wants(Source source, HookRequest request);
}

/// <summary>Helpers for verifiers: comparing secrets and signatures in constant time.</summary>
public static class HookSignatures
{
    /// <summary>
    /// Whether <paramref name="presented"/> is the secret: the SHA-256 digests of both are compared in constant time,
    /// so neither the comparison nor the lengths tell anything.
    /// </summary>
    public static bool TokenMatches(string? presented, ReadOnlySpan<byte> secret)
    {
        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(secret, expected);
        SHA256.HashData(Encoding.UTF8.GetBytes(presented ?? string.Empty), actual);
        return CryptographicOperations.FixedTimeEquals(expected, actual) & !string.IsNullOrEmpty(presented);
    }

    /// <summary>
    /// Whether <paramref name="signature"/> is <paramref name="prefix"/> followed by the hex HMAC-SHA256 of
    /// <paramref name="body"/> keyed by <paramref name="secret"/> (GitHub's <c>sha256=…</c>, Jira's too; Linear's has
    /// no prefix). The HMAC is computed whatever the header holds, and the decoded bytes are compared in constant time.
    /// </summary>
    public static bool HmacSha256HexMatches(string? signature, string prefix, ReadOnlySpan<byte> body, ReadOnlySpan<byte> secret)
    {
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, body, expected);

        Span<byte> given = stackalloc byte[HMACSHA256.HashSizeInBytes];
        var parsed = TryParseHex(signature, prefix, given);
        return CryptographicOperations.FixedTimeEquals(expected, given) & parsed;
    }

    /// <summary>Decodes <paramref name="prefix"/> and exactly <c>2 × into.Length</c> hex digits; false (and zeros) otherwise.</summary>
    public static bool TryParseHex(string? value, string prefix, Span<byte> into)
    {
        into.Clear();
        if (value is null)
            return false;
        var text = value.AsSpan().Trim();
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        text = text[prefix.Length..];
        if (text.Length != into.Length * 2)
            return false;
        var status = Convert.FromHexString(text, into, out _, out var written);
        if (status == System.Buffers.OperationStatus.Done && written == into.Length)
            return true;
        into.Clear();
        return false;
    }
}
