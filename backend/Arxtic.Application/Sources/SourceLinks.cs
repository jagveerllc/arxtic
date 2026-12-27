using System.Text.Json;
using System.Text.RegularExpressions;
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
    [GeneratedRegex("token|secret|signature|credential|passw|api-?key|^app-?id$|access-?key|auth-?key|(^|[^a-z])(key|sig|auth|pwd|pass|jwt|sid|session|code)([^a-z]|$)|^x-(amz|goog)-",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    /// <summary>Letters and digits mixed, too long to be a number or a word.</summary>
    [GeneratedRegex("^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9+/=_.~-]{20,}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyLike();

    /// <summary>
    /// <paramref name="address"/>, as it was written, with <paramref name="change"/> made to the value of each parameter of the query that
    /// is there to let somebody in, given the parameter's name.
    /// </summary>
    public static string ChangeKeys(string address, Func<string, string, string> change)
    {
        var end = address.IndexOf('#') is var fragment && fragment < 0 ? address.Length : fragment;
        var start = address.IndexOf('?', 0, end) + 1;
        if (start == 0)
            return address;
        var parameters = address[start..end].Split('&').Select(parameter =>
        {
            var (name, value) = parameter.Split('=', 2) is [var left, var right] ? (Uri.UnescapeDataString(left), right) : (parameter, "");
            return value != "" && SecretName().IsMatch(name) ? $"{parameter[..^value.Length]}{change(name, value)}" : parameter;
        });
        return $"{address[..start]}{string.Join('&', parameters)}{address[end..]}";
    }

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

    /// <summary>The source's own address, for people outside the workspace: guests of a document (C16.3) and readers of a public page (C21).</summary>
    public static string? PublicUrlOf(Source source) => PublicUrl(source, AddressOf(source)?.AbsoluteUri);

    /// <summary>
    /// An address that a citation of the source has, such as an entry of a feed, for people outside the workspace. Only one of a page, a
    /// feed or a repository, and without a user name, password, query or fragment: another kind of source may carry a key or lead into a
    /// private tool. A repository's name says something already, so it has a link only while anybody can read it, and an address from
    /// before the source was pointed at another repository has none.
    /// </summary>
    public static string? PublicUrl(Source source, string? url)
    {
        if (source.ConnectorType is not (ConnectorType.WebPage or ConnectorType.Rss or ConnectorType.GitHub) || Http(url) is not { } address)
            return null;
        var shown = WithoutQuery(address);
        return source.ConnectorType != ConnectorType.GitHub || source is { ReadOpenly: true, IsUnreadable: false } && IsWithin(AddressOf(source), shown) ? shown : null;
    }

    private static bool IsWithin(Uri? repository, string url) =>
        repository is not null && (url + "/").StartsWith(repository.AbsoluteUri + "/", StringComparison.OrdinalIgnoreCase);

    private static Uri? AddressOf(Source source)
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
