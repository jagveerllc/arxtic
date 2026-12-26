using System.Text;
using System.Text.Json;

namespace Arxtic.Application.GitHub;

public enum GitHubEventKind { Ping, Push, Release, Installation, InstallationRepositories, Other }

/// <summary>
/// The parts of a GitHub webhook delivery that decide what it asks for (CONTRACTS C35.4), from the
/// <c>X-GitHub-Event</c> header and the payload (JSON, or the form encoding's <c>payload</c> field). Shapes follow
/// GitHub's "Webhook events and payloads" reference (push, release, installation).
/// </summary>
public sealed record GitHubEvent(
    GitHubEventKind Kind,
    string? Action,
    string? RepositoryFullName,
    string? DefaultBranch,
    string? Branch,
    bool Deleted,
    long? InstallationId,
    IReadOnlyList<string>? TouchedPaths)
{
    /// <summary>
    /// GitHub may cut a push's commit list, so at this many commits (or none) the paths it touched aren't known
    /// and every source on the branch is checked.
    /// </summary>
    public const int MaxListedCommits = 20;

    private static readonly HashSet<string> ReleaseActions = new(StringComparer.Ordinal) { "published", "released", "edited", "deleted" };

    /// <summary>The event, or null when the payload doesn't parse (never throws).</summary>
    public static GitHubEvent? Parse(string? eventName, ReadOnlySpan<byte> body)
    {
        var kind = eventName?.Trim() switch
        {
            "ping" => GitHubEventKind.Ping,
            "push" => GitHubEventKind.Push,
            "release" => GitHubEventKind.Release,
            "installation" => GitHubEventKind.Installation,
            "installation_repositories" => GitHubEventKind.InstallationRepositories,
            _ => GitHubEventKind.Other
        };
        try
        {
            using var document = JsonDocument.Parse(Json(body));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var repository = Object(root, "repository");
            var gitRef = Text(root, "ref");
            const string heads = "refs/heads/";
            return new GitHubEvent(
                kind,
                Text(root, "action"),
                repository is { } r ? Text(r, "full_name") : null,
                repository is { } d ? Text(d, "default_branch") : null,
                gitRef is not null && gitRef.StartsWith(heads, StringComparison.Ordinal) && gitRef.Length > heads.Length ? gitRef[heads.Length..] : null,
                root.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True,
                Object(root, "installation") is { } installation && installation.TryGetProperty("id", out var id) && id.TryGetInt64(out var value) ? value : null,
                kind == GitHubEventKind.Push ? TouchedPathsOf(root) : null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the event asks for a check of a source with these settings: a push to the branch it reads (its
    /// <c>branch</c>, else the default branch), not deleting it, that touches its paths, unless it reads releases; or a
    /// published, released, edited or deleted release, when it does. The repository is compared case-insensitively.
    /// </summary>
    public bool Concerns(GitHubSourceSettings settings)
    {
        if (RepositoryFullName is null || !RepositoryFullName.Equals(settings.FullName, StringComparison.OrdinalIgnoreCase))
            return false;
        return Kind switch
        {
            GitHubEventKind.Push => !Deleted && Branch is not null && !settings.ReadsReleases
                                    && string.Equals(settings.Branch ?? DefaultBranch, Branch, StringComparison.Ordinal)
                                    && (TouchedPaths is null || settings.Paths.Count == 0 || TouchedPaths.Any(settings.Reads)),
            GitHubEventKind.Release => settings.ReadsReleases && Action is not null && ReleaseActions.Contains(Action),
            _ => false
        };
    }

    /// <summary>Every path a push's commits added, modified or removed; null when the list may be cut (none, or 20 or more).</summary>
    private static List<string>? TouchedPathsOf(JsonElement root)
    {
        if (!root.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array)
            return null;
        var count = commits.GetArrayLength();
        if (count == 0 || count >= MaxListedCommits)
            return null;
        var paths = new List<string>();
        foreach (var commit in commits.EnumerateArray())
        {
            if (commit.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var list in (string[])["added", "modified", "removed"])
                if (commit.TryGetProperty(list, out var files) && files.ValueKind == JsonValueKind.Array)
                    paths.AddRange(files.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!));
        }
        return paths;
    }

    /// <summary>The JSON payload: the body itself, or the <c>payload</c> field of a form-encoded delivery.</summary>
    private static ReadOnlyMemory<byte> Json(ReadOnlySpan<byte> body)
    {
        var text = Encoding.UTF8.GetString(body).TrimStart();
        const string field = "payload=";
        if (text.StartsWith(field, StringComparison.Ordinal))
        {
            var end = text.IndexOf('&');
            var encoded = end < 0 ? text[field.Length..] : text[field.Length..end];
            return Encoding.UTF8.GetBytes(Uri.UnescapeDataString(encoded.Replace('+', ' ')));
        }
        return Encoding.UTF8.GetBytes(text);
    }

    private static JsonElement? Object(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
