using System.Globalization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Simplest connector: returns content directly from the source's ConnectionConfig.
/// Suitable for manually entered text or pasted content. Editing the text is the change signal; an empty note
/// fails its check. A note has no more text than a check would keep.
/// </summary>
public class ManualConnector : ISourceConnector
{
    private readonly ILogger<ManualConnector> _logger;

    public ManualConnector(ILogger<ManualConnector> logger)
    {
        _logger = logger;
    }

    public Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Fetching manual content for source {SourceId}", source.Id);
        if (string.IsNullOrWhiteSpace(source.ConnectionConfig))
            throw new SourceReadException("The note is empty.");
        return Task.FromResult(ConnectorFetch.Content(source.ConnectionConfig, "text/plain"));
    }

    public string? ValidateConfig(string? connectionConfig) => connectionConfig?.Length > SourceChecker.MaxTextChars
        ? $"A note has at most {SourceChecker.MaxTextChars.ToString("N0", CultureInfo.InvariantCulture)} characters. Split a longer one into several."
        : null;

    /// <summary>The note is the whole connection setting, so the notes form writes it; there are no fields.</summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.Manual, "Notes", ConnectorGroup.Files, CredentialProvider: null, CredentialNeed.None, [], [],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Manual, Available: true);
}
