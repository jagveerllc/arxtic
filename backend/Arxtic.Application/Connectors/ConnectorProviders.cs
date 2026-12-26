using Arxtic.Domain.Sources;

namespace Arxtic.Application.Connectors;

/// <summary>
/// The providers a project can connect an account for (CONTRACTS C31.1): their slugs, used in routes and
/// credentials, and the names people see. InboundEmail, web pages, feeds and APIs have none.
/// </summary>
public static class ConnectorProviders
{
    private static readonly IReadOnlyList<(ConnectorType Type, string Slug, string Name)> All =
    [
        (ConnectorType.GitHub, "github", "GitHub"),
        (ConnectorType.GoogleDrive, "google", "Google"),
        (ConnectorType.Notion, "notion", "Notion"),
        (ConnectorType.Slack, "slack", "Slack"),
        (ConnectorType.Jira, "jira", "Jira"),
        (ConnectorType.Linear, "linear", "Linear"),
        (ConnectorType.Confluence, "confluence", "Confluence")
    ];

    /// <summary>Every connector type that has a provider, in this order.</summary>
    public static IReadOnlyList<ConnectorType> Types { get; } = All.Select(p => p.Type).ToList();

    /// <summary>The provider's slug (<c>google</c> for GoogleDrive), or null when the type has none.</summary>
    public static string? SlugOf(ConnectorType type) => All.FirstOrDefault(p => p.Type == type).Slug;

    /// <summary>The provider's name for people (<c>Google</c> for GoogleDrive); the type's own name when it has none.</summary>
    public static string NameOf(ConnectorType type) => All.FirstOrDefault(p => p.Type == type).Name ?? type.ToString();

    /// <summary>The connector type for a slug, compared case-insensitively.</summary>
    public static bool TryParse(string? slug, out ConnectorType type)
    {
        foreach (var provider in All)
        {
            if (string.Equals(provider.Slug, slug, StringComparison.OrdinalIgnoreCase))
            {
                type = provider.Type;
                return true;
            }
        }
        type = default;
        return false;
    }
}
