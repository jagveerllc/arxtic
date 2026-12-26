using System.Text.Json;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.GitHub;

/// <summary>
/// What a GitHub source reads, from its connection settings, as the connector reads them: <c>owner</c>, <c>repo</c>,
/// <c>branch</c> (the default branch when unset), <c>mode</c> (<c>file</c> when unset) and the paths (<c>paths</c>,
/// else <c>path</c>), trimmed of slashes. Hooks use it to tell which pushes and releases concern the source.
/// </summary>
public sealed record GitHubSourceSettings(string Owner, string Repo, string? Branch, string Mode, IReadOnlyList<string> Paths)
{
    /// <summary><c>owner/repo</c>, as GitHub's <c>repository.full_name</c> spells it (compare case-insensitively).</summary>
    public string FullName => $"{Owner}/{Repo}";

    public bool ReadsReleases => Mode == "releases";

    /// <summary>The settings of a GitHub source, or null for another connector or settings without an owner and repository.</summary>
    public static GitHubSourceSettings? Parse(Source source) =>
        source.ConnectorType == ConnectorType.GitHub ? Parse(source.ConnectionConfig) : null;

    public static GitHubSourceSettings? Parse(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig))
            return null;
        try
        {
            using var document = JsonDocument.Parse(connectionConfig);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var owner = Text(root, "owner");
            var repo = Text(root, "repo");
            if (owner is null || repo is null)
                return null;

            var paths = Strings(root, "paths") is { Count: > 0 } list ? list : Text(root, "path") is { } single ? [single] : [];
            return new GitHubSourceSettings(
                owner,
                repo,
                Text(root, "branch"),
                Text(root, "mode")?.ToLowerInvariant() ?? "file",
                paths.Select(p => p.Trim().Trim('/')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="path"/> is one of <see cref="Paths"/> or inside one (whole path segments).</summary>
    public bool Reads(string path) =>
        Paths.Count == 0 || Paths.Any(p => path.Equals(p, StringComparison.Ordinal) || path.StartsWith(p + "/", StringComparison.Ordinal));

    // Settings keys are matched case-insensitively, as the connector reads them (keys that differ only in case are refused).
    private static JsonElement? Property(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static string? Text(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value && value.GetString()!.Trim() is { Length: > 0 } text ? text : null;

    private static List<string> Strings(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];
}
