using System.Net;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Google;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// <see cref="IGoogleDocExport"/>: the Doc's metadata, then Drive's Word export (CONTRACTS C36.5), read through the
/// project's Google account with <see cref="GoogleApi"/>. Google's refusals become the import's problems; nothing
/// Google wrote reaches the answer.
/// </summary>
public sealed class GoogleDocExport(GoogleApi api, GoogleDriveReader reader, ILogger<GoogleDocExport> logger) : IGoogleDocExport
{
    public static readonly IReadOnlyList<string> Allowed = [GoogleDriveReader.DocMime];

    public async Task<GoogleDocFile> ExportDocxAsync(Guid projectId, string fileId, long maxBytes, CancellationToken ct)
    {
        var cap = (int)Math.Min(maxBytes, int.MaxValue);
        try
        {
            var session = await api.SessionAsync(projectId, fileId, ct);
            var file = await reader.MetadataAsync(session, api.Options, fileId, GoogleTarget.File, ct);
            if (file.Trashed)
                throw new GoogleFileUnavailableException("The file is in Google Drive's trash.");
            if (file.MimeType != GoogleDriveReader.DocMime)
                throw new UnsupportedFileTypeException("Only a Google Doc can be imported this way.", Allowed);
            if (file.Size > maxBytes)
                throw new FileTooLargeException(maxBytes, "The exported Google Doc");

            var docx = await reader.ExportDocxAsync(session, api.Options, file.Id, cap, ct);
            logger.LogInformation("Exported Google Doc {FileId} ({Bytes} bytes) for project {ProjectId}", file.Id, docx.Length, projectId);
            return new GoogleDocFile(file.Name, docx);
        }
        catch (OutboundException ex) when (!ex.MayWorkLater)
        {
            throw new FileTooLargeException(maxBytes, "The exported Google Doc");
        }
        catch (GoogleApiException refused) when (refused.Answered == HttpStatusCode.Forbidden && refused.Reason == "exportSizeLimitExceeded")
        {
            throw new FileTooLargeException(maxBytes, "The exported Google Doc");
        }
        catch (GoogleApiException refused) when (refused.Answered is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            throw new GoogleFileUnavailableException(refused.Message);
        }
        catch (GoogleApiException refused)
        {
            throw new GoogleUnavailableException(refused.Message);
        }
        catch (SourceReadException missing) when (missing.Message == GoogleApi.PickAgain)
        {
            throw new GoogleFileUnavailableException(missing.Message);
        }
        catch (SourceBusyException)
        {
            throw new GoogleUnavailableException("Google is rate-limiting requests; try again in a minute.");
        }
        catch (OutboundException)
        {
            throw new GoogleUnavailableException("Google Drive couldn't be reached; try again.");
        }
    }
}
