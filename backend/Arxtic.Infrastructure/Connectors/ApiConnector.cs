using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector that makes HTTP requests to a configured API endpoint.
/// ConnectionConfig expected: {"url":"https://...", "method":"GET", "headers":{...}}
/// Checks are conditional (ETag, Last-Modified) when the server supports them; otherwise the content hash is the
/// change signal. A HEAD source's text is its validator and length headers.
/// </summary>
public sealed partial class ApiConnector(OutboundHttp http, AppSecret app, IOptions<OutboundOptions> outbound, ILogger<ApiConnector> logger)
    : ISourceConnector
{
    private const int MaxUrlChars = 2000;
    private const int MaxHeaders = 20;
    private const int MaxHeaderChars = 16_000;

    /// <summary>
    /// What the request itself decides: where it goes, how it is sent, and whether the content changed since the last check. With
    /// everything that starts with <c>Content-</c> or <c>Proxy-</c>.
    /// </summary>
    private static readonly HashSet<string> OwnHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Expect", "If-None-Match", "If-Modified-Since"
    };

    /// <summary>A token of HTTP (RFC 9110).</summary>
    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,100}$")]
    private static partial Regex HeaderName();

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        logger.LogDebug("Fetching API content for source {SourceId}", source.Id);

        var settings = app.OpenSettingsToRead(source);
        if (ValidateConfig(settings) is { } wrong)
            throw new SourceReadException(wrong);
        var config = ParseConnectionConfig(settings)!;

        var response = await http.SendAsync(
            new OutboundRequest(config.Url!, config.ReadsHeaders ? HttpMethod.Head : HttpMethod.Get)
            {
                Headers = [.. (config.Headers ?? []).Select(h => KeyValuePair.Create(h.Key, h.Value ?? "")), .. SourceRequests.IfChanged(previous)],
                MaxBytes = SourceRequests.MaxBytes
            },
            cancellationToken);
        if (response.IsNotModified)
            return ConnectorFetch.Unmodified(response.ETag, response.LastModified);
        response.EnsureSuccess();

        var content = config.ReadsHeaders
            ? $"ETag: {response.ETag}\nLast-Modified: {response.LastModified}\nContent-Type: {response.MediaType}"
            : response.Text;

        return ConnectorFetch.Content(content, response.MediaType ?? "application/json", response.ETag, response.LastModified);
    }

    /// <summary>The catalog leaves out <c>headers</c>, which hold secrets: the API form asks for them.</summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.Api, "API", ConnectorGroup.Web, CredentialProvider: null, CredentialNeed.None, [],
        [
            new ConfigField("url", "Address", ConfigFieldKind.Url, Required: true, Placeholder: "https://api.example.com/v1/status", MaxLength: MaxUrlChars),
            new ConfigField("method", "Method", ConfigFieldKind.Select, Required: false, Options: ["GET", "HEAD"])
        ],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Daily, Available: true);

    public string? ValidateConfig(string? connectionConfig)
    {
        if (ParseConnectionConfig(connectionConfig) is not { } config)
            return "An API source needs an address: {\"url\": \"https://...\", \"method\": \"GET\" or \"HEAD\", \"headers\": optional names and texts}.";
        if (http.Check(config.Url) is { } wrong)
            return wrong;
        if (config.Url!.Length > MaxUrlChars)
            return $"The address must be {MaxUrlChars} characters or less.";
        if (!config.ReadsHeaders && !config.Reads("GET"))
            return "An API source is read with GET or HEAD.";
        if (config.Headers is not { Count: > 0 } headers)
            return null;

        // Any header can carry a secret.
        if (SecretAddress.Check(config.Url, outbound.Value) is { } insecure)
            return $"An address that is sent headers {insecure}";
        if (headers.Count > MaxHeaders || headers.Sum(h => h.Key.Length + (h.Value?.Length ?? 0)) > MaxHeaderChars)
            return $"At most {MaxHeaders} headers, with {MaxHeaderChars:N0} characters together.";
        foreach (var (name, value) in headers)
        {
            if (!HeaderName().IsMatch(name))
                return "A header's name can have letters, digits and hyphens.";
            if (OwnHeaders.Contains(name) || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                return $"The header {name} can't be set.";
            // Never the value itself: messages are shown and logged.
            if (value is not null && value.Any(c => c is < ' ' or > '~'))
                return $"The header {name} can only have plain letters, digits and signs, in one line.";
        }
        return null;
    }

    public string? Destination(string? connectionConfig) =>
        ISourceConnector.Origin(ParseConnectionConfig(connectionConfig)?.Url);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static ApiConnectionConfig? ParseConnectionConfig(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig)) return null;

        try
        {
            return JsonSerializer.Deserialize<ApiConnectionConfig>(connectionConfig, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record ApiConnectionConfig(
        string? Url,
        string? Method,
        Dictionary<string, string?>? Headers)
    {
        /// <summary>HEAD: for an address whose answer says in its headers whether it changed.</summary>
        public bool ReadsHeaders => Reads("HEAD");

        public bool Reads(string method) =>
            method.Equals(string.IsNullOrWhiteSpace(Method) ? "GET" : Method.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
