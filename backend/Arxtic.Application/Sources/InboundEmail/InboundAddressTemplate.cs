using Jagveer.Platform.Contracts.Problems;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// <c>Sources:InboundEmail:AddressTemplate</c> (CONTRACTS C40.1): a local part holding <c>{token}</c> once, with a
/// fixed prefix and suffix around it, at a domain. Builds a source's address, and finds the token in a recipient.
/// Addresses compare case-insensitively: tokens are lowercase, and providers may change the case of a local part.
/// </summary>
public sealed class InboundAddressTemplate
{
    /// <summary>A token's length: 20 base32 characters, 100 random bits.</summary>
    public const int TokenLength = 20;

    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly SearchValues<char> TokenCharacters = SearchValues.Create(Base32Alphabet);
    private static readonly SearchValues<char> LocalPartCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.+-_=");
    private static readonly SearchValues<char> DomainCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-");

    public string Prefix { get; }
    public string Suffix { get; }
    public string Domain { get; }

    private InboundAddressTemplate(string prefix, string suffix, string domain)
    {
        Prefix = prefix;
        Suffix = suffix;
        Domain = domain;
    }

    /// <summary>The template; throws <see cref="ArgumentException"/> when <see cref="Problem"/> has one.</summary>
    public static InboundAddressTemplate Parse(string template)
    {
        if (Problem(template) is { } problem)
            throw new RuleException(400, $"The address template {problem}");
        var value = template.Trim();
        var at = value.LastIndexOf('@');
        var local = value[..at];
        var token = local.IndexOf(InboundEmailOptions.TokenPlaceholder, StringComparison.Ordinal);
        return new InboundAddressTemplate(
            local[..token].ToLowerInvariant(),
            local[(token + InboundEmailOptions.TokenPlaceholder.Length)..].ToLowerInvariant(),
            value[(at + 1)..].ToLowerInvariant());
    }

    /// <summary>What is wrong with <paramref name="template"/> (a sentence's end), or null.</summary>
    public static string? Problem(string? template)
    {
        var value = template?.Trim() ?? string.Empty;
        var at = value.IndexOf('@');
        if (at < 0 || at != value.LastIndexOf('@'))
            return "must be one email address, with one @.";
        var local = value[..at];
        var domain = value[(at + 1)..];
        var first = local.IndexOf(InboundEmailOptions.TokenPlaceholder, StringComparison.Ordinal);
        if (first < 0 || first != local.LastIndexOf(InboundEmailOptions.TokenPlaceholder, StringComparison.Ordinal)
            || domain.Contains(InboundEmailOptions.TokenPlaceholder, StringComparison.Ordinal))
            return "must hold {token} exactly once, in the part before the @.";
        var rest = local.Remove(first, InboundEmailOptions.TokenPlaceholder.Length);
        if (rest.AsSpan().IndexOfAnyExcept(LocalPartCharacters) >= 0 || local.Length + TokenLength > 64)
            return "may hold only letters, digits and . + - _ = around {token}, in at most 64 characters.";
        if (domain.Length is 0 or > 253 || domain.AsSpan().IndexOfAnyExcept(DomainCharacters) >= 0
            || !domain.Contains('.') || domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains(".."))
            return "needs a domain name after the @, such as in.example.org.";
        return null;
    }

    /// <summary>The address for <paramref name="token"/>.</summary>
    public string Address(string token) => $"{Prefix}{token}{Suffix}@{Domain}";

    /// <summary>
    /// The token in <paramref name="address"/> (a bare address, without a display name or angle brackets), or null
    /// when it isn't one of this template's addresses.
    /// </summary>
    public string? TokenOf(string? address)
    {
        var value = address?.Trim().Trim('<', '>').ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value.Length > 320)
            return null;
        var at = value.LastIndexOf('@');
        if (at < 0 || value[(at + 1)..] != Domain)
            return null;
        var local = value[..at];
        if (local.Length != Prefix.Length + TokenLength + Suffix.Length
            || !local.StartsWith(Prefix, StringComparison.Ordinal) || !local.EndsWith(Suffix, StringComparison.Ordinal))
            return null;
        var token = local.Substring(Prefix.Length, TokenLength);
        return IsToken(token) ? token : null;
    }

    public static bool IsToken(string? token) =>
        token is { Length: TokenLength } && token.AsSpan().IndexOfAnyExcept(TokenCharacters) < 0;

    /// <summary>A new token: 20 lowercase base32 characters from the system's cryptographic random generator.</summary>
    public static string NewToken()
    {
        var builder = new StringBuilder(TokenLength);
        for (var i = 0; i < TokenLength; i++)
            builder.Append(Base32Alphabet[RandomNumberGenerator.GetInt32(Base32Alphabet.Length)]);
        return builder.ToString();
    }

    /// <summary><c>inbound_addresses.token_hash</c>: SHA-256 hex of the token.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
