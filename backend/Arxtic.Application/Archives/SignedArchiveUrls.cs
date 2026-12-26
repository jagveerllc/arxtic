using System.Globalization;
using Arxtic.Application.Common;
using Jagveer.Platform.Runtime;

namespace Arxtic.Application.Archives;

/// <summary>
/// Download links for an export's zip (C48.5) that work without signing in until they expire, so a browser can
/// download it directly: <c>/api/archives/{id}/download?exp={unix seconds}&amp;sig=…</c>, signed with <c>App:SigningSecret</c>, valid
/// <see cref="ValidFor"/>. Only the requester is given one; it stops working when the archive expires or is deleted.
/// </summary>
public sealed class SignedArchiveUrls(AppSecret secret, TimeProvider time)
{
    public const string Purpose = "archives";
    public static readonly TimeSpan ValidFor = TimeSpan.FromMinutes(10);

    public string For(Guid archiveId)
    {
        var exp = time.GetUtcNow().Add(ValidFor).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"/api/archives/{archiveId:D}/download?exp={exp}&sig={secret.Sign(Purpose, Message(archiveId, exp))}";
    }

    /// <summary>Whether <paramref name="sig"/> signs the archive until <paramref name="exp"/>, still ahead and at most <see cref="ValidFor"/> away.</summary>
    public bool IsValid(Guid archiveId, string? exp, string? sig)
    {
        if (string.IsNullOrEmpty(exp) || exp.Length > 12 || !exp.All(char.IsAsciiDigit) || !long.TryParse(exp, CultureInfo.InvariantCulture, out var seconds))
            return false;
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (seconds <= now || seconds > now + (long)ValidFor.TotalSeconds + 60)
            return false;
        return secret.Verify(Purpose, Message(archiveId, exp), sig);
    }

    private static string Message(Guid archiveId, string exp) => $"{archiveId:D}\n{exp}";
}
