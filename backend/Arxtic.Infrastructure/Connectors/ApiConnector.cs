using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector that makes HTTP requests to a configured API endpoint.
/// ConnectionConfig expected: {"url":"https://...", "method":"GET", "headers":{...}}
/// Checks are conditional (ETag, Last-Modified) when the server supports them; otherwise the content hash is the
/// change signal. A HEAD source's text is its validator and length headers.
/// </summary>
public sealed class ApiConnector(OutboundHttp http, ILogger<ApiConnector> logger) : ISourceConnector
{
    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        logger.LogDebug("Fetching API content for source {SourceId}", source.Id);

        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            throw new SourceReadException($"Source {source.Id} has no connection configuration.");

        var config = ParseConnectionConfig(source);
        if (config is null || string.IsNullOrWhiteSpace(config.Url))
            throw new SourceReadException($"Source {source.Id} has invalid connection configuration.");

        var methodName = string.IsNullOrWhiteSpace(config.Method) ? "GET" : config.Method.Trim().ToUpperInvariant();
        if (methodName is not ("GET" or "HEAD"))
            throw new SourceReadException("API connector only allows GET and HEAD.");

        var response = await http.SendAsync(
            new OutboundRequest(config.Url, methodName == "HEAD" ? HttpMethod.Head : HttpMethod.Get)
            {
                Headers = [.. config.Headers ?? [], .. SourceRequests.IfChanged(previous)],
                MaxBytes = SourceRequests.MaxBytes
            },
            cancellationToken);
        if (response.IsNotModified)
            return ConnectorFetch.Unmodified(response.ETag, response.LastModified);
        response.EnsureSuccess();

        var content = methodName == "HEAD"
            ? $"ETag: {response.ETag}\nLast-Modified: {response.LastModified}\nContent-Type: {response.MediaType}"
            : response.Text;

        return ConnectorFetch.Content(content, response.MediaType ?? "application/json", response.ETag, response.LastModified);
    }

    /// <summary>The catalog leaves out <c>headers</c>, which hold secrets: the API form asks for them.</summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.Api, "API", ConnectorGroup.Web, CredentialProvider: null, CredentialNeed.None, [],
        [
            new ConfigField("url", "Address", ConfigFieldKind.Url, Required: true, Placeholder: "https://api.example.com/v1/status", MaxLength: 2000),
            new ConfigField("method", "Method", ConfigFieldKind.Select, Required: false, Options: ["GET", "HEAD"])
        ],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Daily, Available: true);

    public string? Destination(string? connectionConfig) =>
        ISourceConnector.Origin(ParseConnectionConfig(connectionConfig)?.Url);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static ApiConnectionConfig? ParseConnectionConfig(Source source) => ParseConnectionConfig(source.ConnectionConfig);

    private static ApiConnectionConfig? ParseConnectionConfig(string? connectionConfig)
    {
        if (string.IsNullOrWhiteSpace(connectionConfig)) return null;

        try
        {
            return JsonSerializer.Deserialize<ApiConnectionConfig>(connectionConfig, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ApiConnectionConfig(
        string? Url,
        string? Method,
        Dictionary<string, string>? Headers);
}
