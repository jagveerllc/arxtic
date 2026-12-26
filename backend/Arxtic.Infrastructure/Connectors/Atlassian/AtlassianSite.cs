using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Outbound;

namespace Arxtic.Infrastructure.Connectors.Atlassian;

public enum AtlassianFlavor { Cloud, DataCenter }

/// <summary>What tells Atlassian's products apart where an account connects: the REST API's root in each flavor, and who is asking.</summary>
public sealed record AtlassianProduct(ConnectorType Type, string Name, string CloudApi, string DataCenterApi, string WhoAmI)
{
    public static readonly AtlassianProduct Jira = new(ConnectorType.Jira, "Jira", "/rest/api/3", "/rest/api/2", "/myself");
    public static readonly AtlassianProduct Confluence = new(ConnectorType.Confluence, "Confluence", "/wiki/rest/api", "/rest/api", "/user/current");
}

/// <summary>
/// A product's site, as a credential's metadata holds it (CONTRACTS C39.1): <c>{site, flavor, email?}</c>. The site is the
/// credential's fixed destination, so no source can send the token anywhere else. Atlassian Cloud signs requests with
/// Basic <c>email:token</c> (an Atlassian API token); Data Center takes <c>Bearer</c> with a personal access token.
/// </summary>
/// <param name="Url">The normalized base URL: scheme, lower-case host, the port when it isn't the default, and a context
/// path (Data Center's <c>/jira</c>) without its trailing slash.</param>
public sealed record AtlassianSite(AtlassianProduct Product, string Url, AtlassianFlavor Flavor, string? Email)
{
    public const int MaxSiteChars = 500;
    public const int MaxEmailChars = 320;

    /// <summary>The longest origin kept as a credential's account (C33.1's <c>AccountId</c>).</summary>
    public const int MaxOriginChars = 200;

    public const string CloudName = "cloud";
    public const string DataCenterName = "datacenter";

    public string Host => new Uri(Url).Host;

    /// <summary>Scheme, host and port: the credential's <c>AccountId</c>.</summary>
    public string Origin => new Uri(Url).GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    /// <summary>The REST API's root.</summary>
    public string Api => Url + (Flavor == AtlassianFlavor.Cloud ? Product.CloudApi : Product.DataCenterApi);

    public string FlavorName => Flavor == AtlassianFlavor.Cloud ? CloudName : DataCenterName;

    /// <summary>The <c>Authorization</c> header for <paramref name="token"/>.</summary>
    public string Authorization(string token) => Flavor == AtlassianFlavor.Cloud
        ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{token}"))).ToString()
        : new AuthenticationHeaderValue("Bearer", token).ToString();

    /// <summary>The metadata stored with the credential: never secret.</summary>
    public string ToMetadata()
    {
        var metadata = new Dictionary<string, string> { ["site"] = Url, ["flavor"] = FlavorName };
        if (Flavor == AtlassianFlavor.Cloud && Email is not null)
            metadata["email"] = Email;
        return JsonSerializer.Serialize(metadata);
    }

    /// <summary>
    /// Reads <paramref name="metadata"/>: the site (its address alone, see <see cref="SecretAddress"/>), the flavor, and for Cloud the email
    /// address. A problem comes back as the metadata key it's about and a message for people.
    /// </summary>
    public static AtlassianSiteReading Read(AtlassianProduct product, JsonElement metadata, OutboundHttp outbound, OutboundOptions options)
    {
        if (metadata.ValueKind != JsonValueKind.Object)
            return AtlassianSiteReading.Fail("site", $"Give the {product.Name} site's address.");

        var siteText = Text(metadata, "site");
        if (string.IsNullOrWhiteSpace(siteText))
            return AtlassianSiteReading.Fail("site", $"Give the {product.Name} site's address, such as https://your-team.atlassian.net.");
        if (siteText.Length > MaxSiteChars)
            return AtlassianSiteReading.Fail("site", $"The {product.Name} site's address is at most {MaxSiteChars} characters.");
        if (!Uri.TryCreate(siteText.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return AtlassianSiteReading.Fail("site", $"The {product.Name} site must be an absolute https address, such as https://your-team.atlassian.net.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return AtlassianSiteReading.Fail("site", $"The {product.Name} site is its address alone, without a user name, a query or a fragment.");
        var url = Normalize(uri);
        if (SecretAddress.Check(url, options) is { } insecure)
            return AtlassianSiteReading.Fail("site", $"The {product.Name} site {insecure}");
        if (outbound.Check(url) is { } refused)
            return AtlassianSiteReading.Fail("site", refused);
        if (new Uri(url).GetLeftPart(UriPartial.Authority).Length > MaxOriginChars)
            return AtlassianSiteReading.Fail("site", $"The {product.Name} site's host name is too long.");

        var flavor = Text(metadata, "flavor")?.Trim().ToLowerInvariant() switch
        {
            CloudName => AtlassianFlavor.Cloud,
            DataCenterName => AtlassianFlavor.DataCenter,
            _ => (AtlassianFlavor?)null
        };
        // Confluence Cloud's own address ends in /wiki, which its API's root holds.
        if (flavor == AtlassianFlavor.Cloud && url.EndsWith("/wiki", StringComparison.Ordinal))
            url = url[..^"/wiki".Length];
        if (flavor is null)
            return AtlassianSiteReading.Fail("flavor", $"Choose the kind of {product.Name} site: {CloudName} or {DataCenterName}.");

        string? email = null;
        if (flavor == AtlassianFlavor.Cloud)
        {
            email = Text(metadata, "email")?.Trim();
            if (string.IsNullOrEmpty(email))
                return AtlassianSiteReading.Fail("email", $"{product.Name} Cloud needs the email address the API token belongs to.");
            if (email.Length > MaxEmailChars || email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ':')
                || email.IndexOf('@') is <= 0 || email.EndsWith('@'))
                return AtlassianSiteReading.Fail("email", "That isn't an email address.");
        }
        return new AtlassianSiteReading(new AtlassianSite(product, url, flavor.Value, email), null, null);
    }

    /// <summary><c>scheme://host[:port][/path]</c>, lower-case host, without a trailing slash or the default port.</summary>
    private static string Normalize(Uri uri)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()}{path}";
    }

    private static string? Text(JsonElement metadata, string key)
    {
        foreach (var property in metadata.EnumerateObject())
            if (property.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        return null;
    }
}

/// <summary><see cref="AtlassianSite.Read"/>'s answer: the site, or the metadata key at fault and why.</summary>
public sealed record AtlassianSiteReading(AtlassianSite? Site, string? Key, string? Error)
{
    public static AtlassianSiteReading Fail(string key, string error) => new(null, key, error);
}
