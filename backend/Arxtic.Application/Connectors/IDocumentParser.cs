using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Arxtic.Application.Connectors;

/// <summary>
/// Parses uploaded documents (PDF, CSV, TXT) into a text representation. A PDF is read page by page within bounds
/// (pages, output, memory, decoded streams), and the token is checked between pages, so cancelling it ends the work.
/// </summary>
public interface IDocumentParser
{
    /// <summary>Largest file parsed: 10 MiB.</summary>
    const int MaxFileBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Parse a document file into text content.
    /// </summary>
    /// <param name="stream">The file stream</param>
    /// <param name="fileName">Original file name (used to determine type)</param>
    /// <param name="contentType">MIME type of the file</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Parsed text content</returns>
    Task<DocumentParseResult> ParseAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if a file type is supported for parsing.
    /// </summary>
    bool IsSupported(string fileName);
}

public sealed record DocumentParseResult(string Text, string FileType, int OriginalSizeBytes);
