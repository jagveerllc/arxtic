using Arxtic.Application.Common;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Google;

/// <summary>
/// Exports a Google Doc as a Word file through the project's Google account (CONTRACTS C36.5), for C24.1's import.
/// Throws <c>ConnectAgainException</c> when the account it was picked with needs to be connected again,
/// <see cref="GoogleFileUnavailableException"/> when nobody picked the file for this project or Drive won't give it,
/// <c>UnsupportedFileTypeException</c> (415) when it isn't a Google Doc, <c>FileTooLargeException</c> (413) over
/// <paramref name="maxBytes"/> (passed to <see cref="ExportDocxAsync"/>), and <see cref="GoogleUnavailableException"/>
/// when Google is failing or rate-limiting.
/// </summary>
public interface IGoogleDocExport
{
    Task<GoogleDocFile> ExportDocxAsync(Guid projectId, string fileId, long maxBytes, CancellationToken ct);
}

/// <summary>The Doc's name in Drive and its export.</summary>
public sealed record GoogleDocFile(string Name, byte[] Docx);

/// <summary>422 <c>google-file-unavailable</c>: Drive won't give the file to this project's account (gone, not shared, trashed).</summary>
public sealed class GoogleFileUnavailableException(string detail)
    : ProblemException("google-file-unavailable", 422, "Google Drive file unavailable", detail);

/// <summary>502 <c>google-unavailable</c>: Google failed, timed out or is rate-limiting; trying again later may work.</summary>
public sealed class GoogleUnavailableException(string detail)
    : ProblemException("google-unavailable", 502, "Google unavailable", detail);
