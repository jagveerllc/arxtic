using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Connector for user-uploaded static documents (PDF, CSV, TXT).
///
/// Documents are parsed at upload time and the text representation is stored
/// in ConnectionConfig as JSON:
/// {
///   "fileName": "report.pdf",
///   "fileType": "pdf",
///   "originalSizeBytes": 12345,
///   "uploadedAtUtc": "2025-01-01T00:00:00Z",
///   "parsedContent": "...extracted text..."
/// }
///
/// FetchAsync simply reads the pre-parsed text — no external calls needed
/// since the document content doesn't change between refreshes. The upload time is the change signal:
/// only a new upload changes the source.
/// </summary>
public class StaticDocConnector : ISourceConnector
{
    private readonly ILogger<StaticDocConnector> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public StaticDocConnector(ILogger<StaticDocConnector> logger)
    {
        _logger = logger;
    }

    public Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Reading parsed document content for source {SourceId}", source.Id);

        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            throw new SourceReadException($"Source {source.Id} has no document content. Please re-upload the document.");

        var config = ParseConfig(source.ConnectionConfig);
        if (config is null || string.IsNullOrWhiteSpace(config.ParsedContent))
            throw new SourceReadException($"Source {source.Id} has no parsed content. The document may not have been processed correctly.");

        var upload = string.IsNullOrWhiteSpace(config.UploadedAtUtc) ? null : $"upload:{config.UploadedAtUtc}";
        if (upload is not null && previous?.ETag == upload)
            return Task.FromResult(ConnectorFetch.Unmodified(upload));

        var contentType = config.FileType switch
        {
            "pdf" => "application/pdf",
            "csv" => "text/markdown",
            _ => "text/plain"
        };

        return Task.FromResult(ConnectorFetch.Content(config.ParsedContent, contentType, etag: upload));
    }

    /// <summary>Made by an upload (<c>POST …/sources/upload</c>), so there are no fields.</summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.StaticDoc, "Document", ConnectorGroup.Files, CredentialProvider: null, CredentialNeed.None, [], [],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Manual, Available: true);

    private static StaticDocConfig? ParseConfig(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            return JsonSerializer.Deserialize<StaticDocConfig>(raw.Trim(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private sealed record StaticDocConfig(
        string? FileName,
        string? FileType,
        int? OriginalSizeBytes,
        string? UploadedAtUtc,
        string? ParsedContent);
}
