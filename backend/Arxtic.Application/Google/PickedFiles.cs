using System.Text.Json;
using System.Text.RegularExpressions;
using Jagveer.Platform.Runtime.OutsideAccounts;

namespace Arxtic.Application.Google;

/// <summary>A Drive file someone picked for a project in Google's own picker (CONTRACTS C36.1). Google lets Arxtic open no other.</summary>
public sealed record PickedFile(string Id, string Name, string MimeType, DateTimeOffset PickedAt);

/// <summary>
/// The picked files, kept with the project's Google account that can open them: they go when it is disconnected. A file that
/// one project's people picked is no use to another project, even through the same person's account.
/// </summary>
public static partial class PickedFiles
{
    [GeneratedRegex("^[A-Za-z0-9_-]{10,200}$", RegexOptions.CultureInvariant)]
    private static partial Regex Id();

    public static bool IsId(string value) => Id().IsMatch(value);

    /// <summary>The most kept with one account besides those that sources read; the oldest go first.</summary>
    public const int Most = 500;

    /// <summary>The newest first.</summary>
    public static IReadOnlyList<PickedFile> Of(OutsideAccount account) =>
        account.Details is { } details ? JsonSerializer.Deserialize<Details>(details, JsonSerializerOptions.Web)?.Files ?? [] : [];

    /// <summary>What to keep with the account, now that <paramref name="picked"/> were picked too.</summary>
    /// <param name="read">Whether a source of the project reads the file: then it stays, however old.</param>
    public static string Add(OutsideAccount? held, IReadOnlyList<PickedFile> picked, Func<string, bool> read)
    {
        var files = picked.Concat(held is null ? [] : Of(held)).DistinctBy(f => f.Id).Where((f, i) => i < Most || read(f.Id));
        return JsonSerializer.Serialize(new Details([.. files]), JsonSerializerOptions.Web);
    }

    private sealed record Details(IReadOnlyList<PickedFile> Files);
}

/// <summary>A service whose sign-in page has people pick what Arxtic may read.</summary>
public interface IFilePicker
{
    /// <summary>What was picked, out of the address the service sent the browser back to; empty when nothing Arxtic can read was.</summary>
    Task<IReadOnlyList<PickedFile>> PickedAsync(string? ids, OAuthTokens tokens, CancellationToken ct);
}
