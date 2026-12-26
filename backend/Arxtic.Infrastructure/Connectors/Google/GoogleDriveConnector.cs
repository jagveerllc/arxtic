using System.Security.Cryptography;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// The Google Drive connector (CONTRACTS C36): one file that someone picked for the project (a Google Doc as Markdown, a
/// Sheet as a table, Slides, text, JSON or a PDF). Settings: see <see cref="GoogleDriveConfig"/>. Its change signal is its
/// Drive <c>version</c> (<c>drive:&lt;version&gt;</c>): the same version is NotModified, and nothing past the metadata is
/// fetched. Drive's push channels come later; a source's Token hook works (C36.4).
/// </summary>
public sealed class GoogleDriveConnector(GoogleApi api, GoogleDriveReader reader, IOptions<GoogleOptions> options) : ISourceConnector
{
    private readonly GoogleOptions _options = options.Value;

    public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        var (config, error) = GoogleDriveConfig.Parse(source.ConnectionConfig);
        if (config is null)
            throw new SourceReadException(error!);
        var session = await api.SessionAsync(source.ProjectId, config.FileId, cancellationToken);
        var file = await reader.MetadataAsync(session, _options, config.FileId, GoogleTarget.File, cancellationToken);
        if (file.Trashed)
            throw new SourceReadException("The file is in Google Drive's trash.");
        if (!GoogleDriveReader.CanRead(file.MimeType))
            throw new SourceReadException(GoogleDriveReader.UnreadableType);

        // Without a version (never seen from Drive) the content hash is the only signal.
        var validator = file.Version.Length > 0 ? Validator(file.Version) : null;
        if (validator is not null && previous?.ETag == validator)
            return ConnectorFetch.Unmodified(validator);

        var text = await reader.TextAsync(session, _options, file, config.Sheet, config.Range, cancellationToken);
        var contentType = file.MimeType switch
        {
            GoogleDriveReader.DocMime or GoogleDriveReader.SheetMime => "text/markdown",
            _ => "text/plain"
        };
        return ConnectorFetch.Content(text, contentType, etag: validator);
    }

    /// <summary>A validator within the snapshot's cap: the version, or its hash when it is too long.</summary>
    private static string Validator(string version) => "drive:" +
        (version.Length < SourceSnapshot.MaxValidatorChars - 6 ? version : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version))));

    public string? ValidateConfig(string? connectionConfig) =>
        GoogleDriveConfig.Parse(connectionConfig).Error;

    /// <summary>
    /// Available once the OAuth client is set (<c>Sources:Google:ClientId</c> and <c>ClientSecret</c>). It asks for no
    /// account first: picking a file connects the account it was picked with.
    /// </summary>
    public ConnectorDescriptor Describe() => new(
        ConnectorType.GoogleDrive, "Google Drive", ConnectorGroup.Docs, CredentialProvider: "google", CredentialNeed.Optional, [],
        [
            new ConfigField("file", "File", ConfigFieldKind.Text, Required: true,
                Help: "The ID of a Google Doc, Sheet, Slides deck or other file that someone chose for the project in Google Drive.",
                MaxLength: GoogleDriveConfig.MaxValueLength),
            new ConfigField("name", "File name", ConfigFieldKind.Text, Required: false,
                Help: "What people see the file as.", MaxLength: GoogleDriveConfig.MaxValueLength),
            new ConfigField("sheet", "Sheet", ConfigFieldKind.Text, Required: false,
                Help: "Sheets only: the sheet (tab) to read. The first when empty.",
                MaxLength: GoogleDriveConfig.MaxSheetNameLength),
            new ConfigField("range", "Range", ConfigFieldKind.Text, Required: false,
                Help: $"Sheets only: an A1 range such as A1:F200. At most {_options.SheetRows} rows and {_options.SheetColumns} columns are read.",
                Placeholder: "A1:F200", MaxLength: 40)
        ],
        HookModes: [], AppHook: false, ListsItems: false, CheckInterval.Daily,
        Available: _options.Configured);
}
