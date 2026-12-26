using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Jagveer.Platform.Runtime.SignIn;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// Hook IDs and secrets (CONTRACTS C34.1): an ID is 16 random bytes as base64url, 22 characters, and a secret one of
/// <see cref="SecretTokens"/>.
/// </summary>
public static class HookSecrets
{
    public const int HookIdLength = 22;

    /// <summary>Longest secret a provider may give (Linear mode's pasted signing secret).</summary>
    public const int MaxProviderSecretLength = 200;

    private static readonly SearchValues<char> Base64UrlAlphabet =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    /// <summary>
    /// What an unknown hook ID is verified against, so it does the same work as a real hook with a wrong secret. Random
    /// per process and as long as a real secret; a request is never accepted against it.
    /// </summary>
    public static ReadOnlySpan<byte> DummySecret => Dummy;

    private static readonly byte[] Dummy = Encoding.UTF8.GetBytes(NewSecret());

    public static string NewHookId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    public static string NewSecret() => SecretTokens.Create(string.Empty);

    /// <summary>Whether <paramref name="hookId"/> has a hook ID's shape: 22 base64url characters.</summary>
    public static bool IsWellFormedHookId(string? hookId) =>
        hookId is { Length: HookIdLength } && hookId.AsSpan().IndexOfAnyExcept(Base64UrlAlphabet) < 0;

    /// <summary>A hook ID's first characters, for logs: enough to tell hooks apart, too few to use.</summary>
    public static string LogPrefix(string? hookId) =>
        hookId is null ? "-" : hookId.Length <= 6 ? hookId : hookId[..6];
}
