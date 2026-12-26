using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Docx;
using Jagveer.Platform.Runtime.Outbound;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>A Drive file's metadata (Drive API v3 <c>File</c>), as the connector reads it.</summary>
public sealed record DriveFile(
    string Id, string Name, string MimeType, string Version, bool Trashed, long? Size);

/// <summary>
/// Reads Drive files as text (CONTRACTS C36.3): Google Docs as Markdown (Drive's <c>text/markdown</c> export, else
/// <c>text/plain</c>), Sheets as a table through the Sheets API, Slides as plain text, text and JSON files as they are, and
/// PDFs through <see cref="IDocumentParser"/>. Every read has a byte cap, and text past it is cut with a marker.
/// </summary>
public sealed class GoogleDriveReader(IDocumentParser parser)
{
    public const string DocMime = "application/vnd.google-apps.document";
    public const string SheetMime = "application/vnd.google-apps.spreadsheet";
    public const string SlidesMime = "application/vnd.google-apps.presentation";
    public const string PdfMime = "application/pdf";

    /// <summary>The most text Arxtic keeps from one file (1.5 MB, C31.3's per-request cap).</summary>
    public const int MaxFileTextBytes = SourceRequests.MaxBytes;

    /// <summary>The most an export or a Sheets values answer may hold: Drive's own export limit is 10 MB.</summary>
    public const int MaxExportBytes = 10 * 1024 * 1024;

    /// <summary>The largest PDF read (<see cref="IDocumentParser.MaxFileBytes"/>).</summary>
    public const int MaxPdfBytes = IDocumentParser.MaxFileBytes;

    public const string FileFields = "id,name,mimeType,version,trashed,size";

    public const string UnreadableType = "Arxtic can't read this file type from Drive.";

    /// <summary>What Google's picker shows. The rest of <see cref="CanRead"/>'s text types can't be listed there.</summary>
    public static readonly IReadOnlyList<string> Pickable =
        [DocMime, SheetMime, SlidesMime, PdfMime, "text/plain", "text/markdown", "text/csv", "application/json"];

    /// <summary>Whether Arxtic reads files of <paramref name="mimeType"/>.</summary>
    public static bool CanRead(string mimeType) =>
        mimeType is DocMime or SheetMime or SlidesMime or PdfMime or "application/json"
        || mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase);

    public static string FileUrl(GoogleOptions options, string id, string? fields = FileFields) =>
        $"{options.Api}/drive/v3/files/{Uri.EscapeDataString(id)}?" +
        (fields is null ? "" : $"fields={Uri.EscapeDataString(fields)}&") + "supportsAllDrives=true";

    /// <summary><c>files.get</c>: the file's metadata.</summary>
    public async Task<DriveFile> MetadataAsync(GoogleSession session, GoogleOptions options, string id, GoogleTarget target, CancellationToken ct) =>
        Read(await session.GetJsonAsync(FileUrl(options, id), target, ct))
        ?? throw new GoogleApiException(HttpStatusCode.OK, null, "Google Drive's answer has no file in it.");

    /// <summary>
    /// The file's text. <paramref name="sheet"/> and <paramref name="range"/> choose what a
    /// Sheets file gives (the named sheet, else the first).
    /// </summary>
    public async Task<string> TextAsync(
        GoogleSession session, GoogleOptions options, DriveFile file, string? sheet, A1Range? range, CancellationToken ct)
    {
        switch (file.MimeType)
        {
            case DocMime:
                return Cut(await ExportDocAsync(session, options, file.Id, ct), MaxFileTextBytes);
            case SlidesMime:
                return Cut((await ExportAsync(session, options, file.Id, "text/plain", MaxExportBytes, ct)).Text, MaxFileTextBytes);
            case SheetMime:
                return Cut(await SheetAsync(session, options, file.Id, sheet, range, ct), MaxFileTextBytes);
            case PdfMime:
                return await PdfAsync(session, options, file, ct);
        }
        if (!CanRead(file.MimeType))
            throw new SourceReadException(UnreadableType);

        // Text: only the first MaxFileTextBytes are asked for (Drive answers a Range with 206).
        IEnumerable<KeyValuePair<string, string>>? range206 = file.Size > MaxFileTextBytes
            ? [new("Range", $"bytes=0-{(MaxFileTextBytes - 1).ToString(CultureInfo.InvariantCulture)}")]
            : null;
        var body = await session.GetAsync(MediaUrl(options, file.Id), GoogleTarget.File, MaxExportBytes, range206, ct);
        var cut = file.Size > MaxFileTextBytes || body.Body.Length > MaxFileTextBytes;
        var text = Text(body, MaxFileTextBytes);
        return cut ? WithMarker(text, MaxFileTextBytes) : text;
    }

    /// <summary>The Doc as a Word file (C36.5), at most <paramref name="maxBytes"/>.</summary>
    public async Task<byte[]> ExportDocxAsync(GoogleSession session, GoogleOptions options, string id, int maxBytes, CancellationToken ct) =>
        (await ExportAsync(session, options, id, DocxFiles.ContentType, maxBytes, ct)).Body;

    private static async Task<string> ExportDocAsync(GoogleSession session, GoogleOptions options, string id, CancellationToken ct)
    {
        try
        {
            return (await ExportAsync(session, options, id, "text/markdown", MaxExportBytes, ct)).Text;
        }
        catch (GoogleApiException refused) when (refused.Answered == HttpStatusCode.BadRequest)
        {
            // A Drive without the Markdown export: plain text.
            return (await ExportAsync(session, options, id, "text/plain", MaxExportBytes, ct)).Text;
        }
    }

    private static Task<OutboundResponse> ExportAsync(GoogleSession session, GoogleOptions options, string id, string mimeType, int maxBytes, CancellationToken ct) =>
        session.GetAsync(
            $"{options.Api}/drive/v3/files/{Uri.EscapeDataString(id)}/export?mimeType={Uri.EscapeDataString(mimeType)}",
            GoogleTarget.File, maxBytes, null, ct);

    private static string MediaUrl(GoogleOptions options, string id) =>
        $"{options.Api}/drive/v3/files/{Uri.EscapeDataString(id)}?alt=media&supportsAllDrives=true";

    private async Task<string> PdfAsync(GoogleSession session, GoogleOptions options, DriveFile file, CancellationToken ct)
    {
        if (file.Size > MaxPdfBytes)
            throw new SourceReadException($"The PDF is larger than {MaxPdfBytes / (1024 * 1024)} MB, the most Arxtic reads.");
        var body = await session.GetAsync(MediaUrl(options, file.Id), GoogleTarget.File, MaxPdfBytes, null, ct);
        using var stream = new MemoryStream(body.Body, writable: false);
        return (await parser.ParseAsync(stream, "file.pdf", PdfMime, ct)).Text;
    }

    /// <summary>A Sheets file as a table: one sheet, its range cut to the caps (C36.3).</summary>
    private static async Task<string> SheetAsync(
        GoogleSession session, GoogleOptions options, string id, string? sheet, A1Range? range, CancellationToken ct)
    {
        var spreadsheet = $"{options.SheetsApi}/v4/spreadsheets/{Uri.EscapeDataString(id)}";
        var title = sheet;
        if (title is null)
        {
            var properties = await session.GetJsonAsync($"{spreadsheet}?fields={Uri.EscapeDataString("sheets.properties")}", GoogleTarget.Sheet, ct);
            var sheets = properties.TryGetProperty("sheets", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Select(s => s.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default)
                    .Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
                    .ToList()
                : [];
            if (sheets.Count == 0)
                throw new GoogleApiException(HttpStatusCode.OK, null, "The spreadsheet has no sheets Arxtic can read.");
            title = sheets[0].GetProperty("title").GetString()!;
        }

        var a1 = $"{GoogleSheetTable.QuoteSheet(title)}!{(range ?? A1Range.Whole).Bounded(options.SheetRows, options.SheetColumns)}";
        var values = await session.GetJsonAsync(
            $"{spreadsheet}/values/{Uri.EscapeDataString(a1)}?majorDimension=ROWS&valueRenderOption=FORMATTED_VALUE",
            GoogleTarget.Sheet, ct, MaxExportBytes);
        return GoogleSheetTable.Write(values, options.SheetRows, options.SheetColumns);
    }

    /// <summary>The file in a <c>files.get</c> answer, or null when it lacks an id, name or type.</summary>
    public static DriveFile? Read(JsonElement file)
    {
        if (file.ValueKind != JsonValueKind.Object)
            return null;
        string? Text(string key) => file.TryGetProperty(key, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        } : null;

        var (id, name, mimeType) = (Text("id"), Text("name"), Text("mimeType"));
        if (string.IsNullOrEmpty(id) || name is null || string.IsNullOrEmpty(mimeType))
            return null;
        return new DriveFile(
            id, name, mimeType, Text("version") ?? string.Empty,
            file.TryGetProperty("trashed", out var trashed) && trashed.ValueKind == JsonValueKind.True,
            long.TryParse(Text("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null);
    }

    /// <summary>A body as text, at most <paramref name="maxBytes"/> of it, without a character cut in half at the end.</summary>
    private static string Text(OutboundResponse answer, int maxBytes) =>
        answer.Body.Length > maxBytes ? (answer with { Body = answer.Body[..maxBytes] }).Text.TrimEnd('\uFFFD') : answer.Text;

    public static string Marker(int maxBytes) =>
        string.Create(CultureInfo.InvariantCulture, $"[... cut: Arxtic reads the first {maxBytes:N0} bytes of a file ...]");

    /// <summary><paramref name="text"/> cut to <paramref name="maxBytes"/> of UTF-8, with a marker when it was cut.</summary>
    public static string Cut(string text, int maxBytes) =>
        Encoding.UTF8.GetByteCount(text) <= maxBytes ? text : WithMarker(Prefix(text, maxBytes), maxBytes);

    /// <summary>The longest start of <paramref name="text"/> within <paramref name="maxBytes"/> of UTF-8, without a character cut in half.</summary>
    public static string Prefix(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        var bytes = Encoding.UTF8.GetBytes(text);
        return Encoding.UTF8.GetString(bytes, 0, Math.Max(0, maxBytes)).TrimEnd('\uFFFD');
    }

    private static string WithMarker(string text, int maxBytes) => $"{text.TrimEnd()}\n\n{Marker(maxBytes)}";
}
