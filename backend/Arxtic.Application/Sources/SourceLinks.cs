using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.Sources;

/// <summary>
/// The address of a source, where it is shown away from the source's own settings: in citations, to the AI model, to assistants, and to
/// people outside the workspace.
/// </summary>
public static partial class SourceLinks
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>A parameter that is there to let somebody in, by its name.</summary>
    [GeneratedRegex("token|secret|signature|credential|passw|api-?key|access-?key|auth-?key|(^|[^a-z])(key|sig|auth|pwd|pass|jwt|sid|session|code)([^a-z]|$)|^x-(amz|goog)-",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    /// <summary>Letters and digits mixed, too long to be a number or a word.</summary>
    [GeneratedRegex("^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9+/=_.~-]{20,}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyLike();

    /// <summary>
    /// The page, feed, API or repository, for people of the workspace and for the model. Without a user name, a password or, when the
    /// query seems to hold a key, the query.
    /// </summary>
    public static string? UrlOf(Source source)
    {
        if (AddressOf(source) is not { } address)
            return null;
        var holdsKey = address.Query.TrimStart('?').Split('&').Any(parameter =>
        {
            var nameAndValue = parameter.Split('=', 2).Select(Uri.UnescapeDataString).ToList();
            return SecretName().IsMatch(nameAndValue[0]) || nameAndValue.Any(KeyLike().IsMatch);
        });
        return holdsKey ? WithoutQuery(address) : new UriBuilder(address) { UserName = "", Password = "", Fragment = "" }.Uri.AbsoluteUri;
    }

    /// <summary>
    /// For anybody: an address of a page, a feed or a repository, without a user name, password, query or fragment. Never one of another
    /// kind of source, which may carry a key or lead into a private tool.
    /// </summary>
    public static string? PublicUrl(ConnectorType type, string? url) =>
        type is ConnectorType.WebPage or ConnectorType.Rss or ConnectorType.GitHub && Http(url) is { } address ? WithoutQuery(address) : null;

    internal static Uri? AddressOf(Source source)
    {
        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            return null;
        try
        {
            var config = JsonSerializer.Deserialize<Config>(source.ConnectionConfig, Json);
            return Http(source.ConnectorType switch
            {
                ConnectorType.WebPage or ConnectorType.Api => config?.Url,
                ConnectorType.Rss => config?.FeedUrl,
                ConnectorType.GitHub when !string.IsNullOrWhiteSpace(config?.Owner) && !string.IsNullOrWhiteSpace(config.Repo) =>
                    $"https://github.com/{Uri.EscapeDataString(config.Owner.Trim())}/{Uri.EscapeDataString(config.Repo.Trim())}",
                _ => null
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Uri? Http(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : null;

    private static string WithoutQuery(Uri address) =>
        new UriBuilder(address) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;

    private sealed record Config(string? Url, string? FeedUrl, string? Owner, string? Repo);
}

/// <summary>
/// What people outside the workspace may know about where a source is: guests of a document (C16.3) and readers of a public page (C21).
/// A repository's name says something already, so it has a link there only when it was read without a token and without the project's
/// GitHub connection: then it is public.
/// </summary>
public sealed class PublicSourceLinks(IProjectAccountRepository accounts)
{
    private readonly Dictionary<Guid, JsonElement?> _connections = [];

    /// <summary>The source's own address, for anybody.</summary>
    public async Task<string?> UrlOfAsync(Source source, CancellationToken ct) => await UrlAsync(source, SourceLinks.AddressOf(source)?.AbsoluteUri, ct);

    /// <summary>An address that a citation of the source has, such as an entry of a feed, for anybody.</summary>
    public async Task<string?> UrlAsync(Source source, string? url, CancellationToken ct) =>
        SourceLinks.PublicUrl(source.ConnectorType, url) is { } shown && !await MayBePrivateAsync(source, ct) ? shown : null;

    private async Task<bool> MayBePrivateAsync(Source source, CancellationToken ct)
    {
        if (GitHubSourceSettings.Parse(source) is not { } settings)
            return false;
        if (source.LastReadAtUtc is null || source.IsUnreadable || ConnectionConfigRedactor.Redact(source.ConnectionConfig).HasToken)
            return true;
        if (!_connections.TryGetValue(source.ProjectId, out var connection))
        {
            var account = await accounts.FindAsync(source.ProjectId, ConnectorType.GitHub, ct);
            _connections[source.ProjectId] = connection = account?.Details is { } details ? JsonSerializer.Deserialize<JsonElement>(details) : null;
        }
        return connection is { } listed && GitHubAppRepositories.Refusal(listed, settings.Owner, settings.Repo) is null;
    }
}
