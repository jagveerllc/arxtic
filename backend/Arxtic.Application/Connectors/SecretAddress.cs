using Jagveer.Platform.Runtime.Outbound;

namespace Arxtic.Application.Connectors;

/// <summary>An address that is sent a secret: a provider's API, a Jira site, a channel's webhook.</summary>
public static class SecretAddress
{
    /// <summary>
    /// What is wrong with <paramref name="url"/>, as the end of a sentence, or null: an https URL, or http on this machine
    /// or a host in <c>Outbound:AllowedHosts</c>. Each request checks where it leads.
    /// </summary>
    public static string? Check(string? url, OutboundOptions outbound)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return "must be an absolute https URL.";
        if (uri.UserInfo.Length > 0)
            return "can't have a user name or password.";
        return uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback || outbound.AllowedHosts?.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) == true
            ? null
            : "must use https.";
    }

    /// <summary>The problems of settings that hold such addresses. An empty one means the default.</summary>
    public static IEnumerable<string> Check(OutboundOptions outbound, params IEnumerable<(string Setting, string? Url)> settings) =>
        from s in settings
        where !string.IsNullOrWhiteSpace(s.Url)
        let wrong = Check(s.Url, outbound)
        where wrong is not null
        select $"{s.Setting} {wrong}";
}
