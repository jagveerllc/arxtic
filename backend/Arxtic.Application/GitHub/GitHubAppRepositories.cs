using System.Globalization;
using System.Text.Json;

namespace Arxtic.Application.GitHub;

/// <summary>
/// Which repositories a project's GitHub App connection may read (CONTRACTS C35.2): those GitHub listed, when the App was
/// installed or the connection refreshed, as both in the installation and readable by the person who connected it.
/// An installation lists every repository it covers, and an organization's installation reaches the person through
/// any one of them, so the installation alone proves nothing about the others. The list is kept in the credential's
/// metadata with who listed it and when; a connection without one (made before this check) reads nothing until it's
/// connected again. Each repository's GitHub ID is kept too (<see cref="RepositoryIdsKey"/>), and tokens are minted for
/// the ID: a repository renamed after the list was made, and a new one created under its old name, never trade places.
/// </summary>
public static class GitHubAppRepositories
{
    /// <summary>The metadata key of the list: lower-case <c>owner/repo</c> names.</summary>
    public const string RepositoriesKey = "repositories";

    /// <summary>The metadata key of the GitHub login of the person whose access the list is.</summary>
    public const string ListedByKey = "listedBy";

    /// <summary>The metadata key of when the list was made (ISO 8601, UTC).</summary>
    public const string ListedAtKey = "listedAt";

    /// <summary>The metadata key of each listed repository's GitHub ID, by its lower-case <c>owner/repo</c>.</summary>
    public const string RepositoryIdsKey = "repositoryIds";

    /// <summary>The credential's metadata for <paramref name="installation"/>, listed at <paramref name="listedAt"/>.</summary>
    public static string Metadata(GitHubInstallation installation, DateTimeOffset listedAt) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["accountLogin"] = installation.AccountLogin,
            ["accountType"] = installation.AccountType,
            ["repositorySelection"] = installation.RepositorySelection,
            [RepositoriesKey] = installation.Repositories.Select(r => r.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray(),
            [ListedByKey] = installation.UserLogin,
            [ListedAtKey] = listedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            [RepositoryIdsKey] = (installation.RepositoryIds ?? new Dictionary<string, long>())
                .GroupBy(r => r.Key.ToLowerInvariant(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal)
        });

    /// <summary>
    /// The GitHub ID listed for <paramref name="owner"/>/<paramref name="repo"/>, or null when the connection was made
    /// before IDs were kept (its tokens are then minted by name, as before).
    /// </summary>
    public static long? RepositoryId(JsonElement metadata, string owner, string repo) =>
        metadata.ValueKind == JsonValueKind.Object
        && metadata.TryGetProperty(RepositoryIdsKey, out var ids) && ids.ValueKind == JsonValueKind.Object
        && ids.TryGetProperty($"{owner.Trim()}/{repo.Trim()}".ToLowerInvariant(), out var id) && id.TryGetInt64(out var value) && value > 0
            ? value
            : null;

    /// <summary>
    /// Why the connection may not read <paramref name="owner"/>/<paramref name="repo"/>, for a
    /// <c>CredentialRejectedException</c> ("Reconnect GitHub: …"), or null when it may.
    /// </summary>
    public static string? Refusal(JsonElement metadata, string owner, string repo)
    {
        var fullName = $"{owner.Trim()}/{repo.Trim()}";
        if (metadata.ValueKind != JsonValueKind.Object
            || !metadata.TryGetProperty(RepositoriesKey, out var repositories) || repositories.ValueKind != JsonValueKind.Array)
            return "this GitHub App connection doesn't record which repositories it may read; connect GitHub again to record them";
        foreach (var repository in repositories.EnumerateArray())
            if (repository.ValueKind == JsonValueKind.String
                && string.Equals(repository.GetString(), fullName, StringComparison.OrdinalIgnoreCase))
                return null;
        var who = metadata.TryGetProperty(ListedByKey, out var by) && by.ValueKind == JsonValueKind.String && by.GetString() is { Length: > 0 } login
            ? login
            : "the person who connected it";
        return $"{fullName} isn't among the repositories {who} could read through the GitHub App when connecting it; " +
               "connecting GitHub again refreshes the list";
    }
}
