using System.Security.Cryptography;
using Jagveer.Platform.Runtime;
using Microsoft.AspNetCore.DataProtection;

namespace Arxtic.Application.Common;

/// <summary>
/// Secrets the app has to read again, encrypted with <c>App:SigningSecret</c> (CONTRACTS C33.2). Each value has a key for
/// what it is and whose it is, so one copied to another row can't be read there.
/// </summary>
public static class StoredSecrets
{
    /// <summary>A source's hook secret, by source (C34.1).</summary>
    public const string Hook = "source-hook";

    /// <summary>The token in a source's email address, by source (C40.1).</summary>
    public const string InboundAddress = "inbound-address";

    /// <summary>A document link's token, by link (C16.2).</summary>
    public const string DocumentLink = "document-link";

    /// <summary>A secret in a source's settings, by source (<see cref="Sources.SourceSecrets"/>).</summary>
    public const string SourceSetting = "source-setting";

    public static string Seal(this AppSecret app, string purpose, Guid id, string value) =>
        app.CreateProtector(purpose, id.ToString()).Protect(value);

    /// <summary>Null when it can't be read: the setting was changed without keeping the old secret, or it's another row's.</summary>
    public static string? Open(this AppSecret app, string purpose, Guid id, string stored)
    {
        try
        {
            return app.CreateProtector(purpose, id.ToString()).Unprotect(stored);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
