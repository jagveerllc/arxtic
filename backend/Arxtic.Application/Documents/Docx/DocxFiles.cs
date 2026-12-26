using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Docx;

/// <summary>The <c>Documents</c> configuration section: the DOCX import cap (CONTRACTS C24.1).</summary>
public sealed class DocumentsOptions
{
    public const string SectionName = "Documents";
    public const long DefaultMaxDocxImportBytes = 10 * 1024 * 1024;

    /// <summary>
    /// The largest the setting may be: the collab service converts at most this (its imported images are capped at 20 MiB
    /// in all anyway), and the file goes to it in base64 within its 32 MiB internal body cap.
    /// </summary>
    public const long LargestMaxDocxImportBytes = 20 * 1024 * 1024;

    /// <summary>The largest DOCX file imported, in bytes. Markdown and HTML stay at 2 MiB.</summary>
    public long MaxDocxImportBytes { get; set; } = DefaultMaxDocxImportBytes;

    /// <summary>
    /// Versions older than this many days are pruned once a day, keeping each document's latest
    /// <see cref="VersionsKeptPerDocument"/> and every named version. Null (the default) keeps every version.
    /// </summary>
    public int? VersionRetentionDays { get; set; }

    /// <summary>The newest versions of each document kept however old (with <see cref="VersionRetentionDays"/>).</summary>
    public int VersionsKeptPerDocument { get; set; } = 50;
}

public sealed class DocumentsOptionsValidator : IValidateOptions<DocumentsOptions>
{
    public ValidateOptionsResult Validate(string? name, DocumentsOptions options)
    {
        var errors = new List<string>();
        if (options.MaxDocxImportBytes is < 1 or > DocumentsOptions.LargestMaxDocxImportBytes)
            errors.Add($"Documents:MaxDocxImportBytes must be 1 to {DocumentsOptions.LargestMaxDocxImportBytes} bytes (20 MiB).");
        if (options.VersionRetentionDays is < 1 or > 36_500)
            errors.Add("Documents:VersionRetentionDays must be 1 to 36500 days, or empty to keep every version.");
        if (options.VersionsKeptPerDocument is < 1 or > 100_000)
            errors.Add("Documents:VersionsKeptPerDocument must be 1 to 100000.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>
/// DOCX files as the API sees them (CONTRACTS C24): recognizing one, and the images an import brings. Everything inside
/// the file is the collab service's to read; here only <c>[Content_Types].xml</c> is opened, through a bounded read.
/// </summary>
public static class DocxFiles
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string Extension = ".docx";

    /// <summary>The Word main document part's content type, which a <c>.docx</c> declares.</summary>
    public const string MainPartContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    /// <summary>How an imported image is referenced in the converted document, until it is stored.</summary>
    public const string ImageRefPrefix = "arxtic-import:";

    /// <summary>The most of <c>[Content_Types].xml</c> read; a real one is a few kilobytes.</summary>
    private const int MaxContentTypesBytes = 256 * 1024;

    private static readonly HashSet<string> ImageTypes = [FileTypes.Png, FileTypes.Jpeg, FileTypes.Gif, FileTypes.Webp];

    /// <summary>
    /// Whether the bytes are a <c>.docx</c>: a ZIP whose <c>[Content_Types].xml</c> gives some part the Word main document's
    /// content type. Read without a DTD or resolver, and at most <see cref="MaxContentTypesBytes"/> of it whatever its
    /// entry claims, so a crafted file can't make this read much.
    /// </summary>
    public static bool IsWordDocument(byte[] content)
    {
        if (content.Length < 4 || content[0] != 0x50 || content[1] != 0x4B || content[2] != 3 || content[3] != 4)
            return false;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            var entry = zip.GetEntry("[Content_Types].xml");
            if (entry is null || entry.Length > MaxContentTypesBytes)
                return false;
            using var stream = entry.Open();
            var buffer = new byte[MaxContentTypesBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0)
                read += n;
            if (read > MaxContentTypesBytes)
                return false;

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true };
            using var reader = XmlReader.Create(new MemoryStream(buffer, 0, read, writable: false), settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Override" &&
                    string.Equals(reader.GetAttribute("ContentType")?.Trim(), MainPartContentType, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The imported images that can be stored: their type, read from their bytes, is PNG, JPEG, GIF or WebP, and each is at
    /// most <paramref name="maxFileBytes"/> (<c>Storage:MaxFileBytes</c>). Others are left out with a warning.
    /// </summary>
    public static IReadOnlyList<(CollabImportedImage Image, string ContentType)> StorableImages(
        IReadOnlyList<CollabImportedImage> images, long maxFileBytes, ICollection<string> warnings)
    {
        var kept = new List<(CollabImportedImage, string)>();
        foreach (var image in images)
        {
            var type = FileTypes.Detect(image.Data, null, "image");
            if (type is null || !ImageTypes.Contains(type) || !image.Ref.StartsWith(ImageRefPrefix, StringComparison.Ordinal))
            {
                warnings.Add("An image was left out: it isn't a PNG, JPEG, GIF or WebP image.");
                continue;
            }
            if (image.Data.LongLength > maxFileBytes)
            {
                warnings.Add($"An image of {image.Data.LongLength / 1024} KiB was left out: files are at most {maxFileBytes / 1024} KiB here.");
                continue;
            }
            kept.Add((image, type));
        }
        return kept;
    }

    /// <summary>
    /// The converted document with each image's reference replaced by its stored file's ID. An image whose reference isn't
    /// in <paramref name="fileIds"/> (left out, or not this import's) becomes an empty paragraph, so the document still
    /// fits the schema and points at no other file.
    /// </summary>
    public static JsonNode WithFileIds(JsonNode document, IReadOnlyDictionary<string, Guid> fileIds)
    {
        Rewrite(document, fileIds, depth: 0);
        return document;
    }

    private static void Rewrite(JsonNode node, IReadOnlyDictionary<string, Guid> fileIds, int depth)
    {
        if (depth > 512 || node is not JsonObject obj || obj["content"] is not JsonArray children)
            return;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] is not JsonObject child)
                continue;
            if ((string?)child["type"] is "image")
            {
                var reference = child["attrs"] is JsonObject attrs && attrs["fileId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                if (reference is not null && fileIds.TryGetValue(reference, out var fileId))
                    ((JsonObject)child["attrs"]!)["fileId"] = fileId.ToString("D");
                else
                    children[i] = new JsonObject { ["type"] = "paragraph" };
                continue;
            }
            Rewrite(child, fileIds, depth + 1);
        }
    }

    /// <summary>A stored image's name: <c>image-3.png</c>, its extension following its type.</summary>
    public static string ImageName(CollabImportedImage image, string contentType) =>
        FileNames.WithExtensionFor($"image-{image.Ref[ImageRefPrefix.Length..]}", contentType);
}

/// <summary>
/// The images a DOCX export carries (CONTRACTS C24.2): the files the document shows (its stored projection's <c>files</c>,
/// which trails the live document by the collab service's save delay) that the caller may read, loaded in document order
/// up to <see cref="MaxBytes"/> in all. Images past that, of another type, or whose storage fails, are left for the
/// collab service to show as a placeholder.
/// </summary>
public sealed class DocxExportImages(IDocumentRepository documents, IDocumentFileRepository files, FileStore store, FileDownloads downloads, ILogger<DocxExportImages> logger)
{
    /// <summary>20 MiB: in base64 within the collab service's 32 MiB internal body cap.</summary>
    public const long MaxBytes = 20 * 1024 * 1024;

    private static readonly HashSet<string> ImageTypes = [FileTypes.Png, FileTypes.Jpeg, FileTypes.Gif, FileTypes.Webp];

    /// <param name="readable">Of the candidate file IDs, the ones the caller may see in this document.</param>
    /// <param name="alsoShown">Files embedded sections show (CONTRACTS C42.3), after the document's own.</param>
    public async Task<IReadOnlyDictionary<Guid, CollabExportImage>> LoadAsync(
        Document document, Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> readable, CancellationToken cancellationToken,
        bool guest, IReadOnlyCollection<Guid>? alsoShown = null, Projection? projection = null)
    {
        projection ??= await documents.GetProjectionAsync(document.Id, cancellationToken);
        var shown = (projection?.Files ?? []).Concat(alsoShown ?? []).Distinct().ToList();
        var images = new Dictionary<Guid, CollabExportImage>();
        if (shown.Count == 0)
            return images;
        var allowed = await readable(shown, cancellationToken);
        long total = 0;
        foreach (var id in shown.Where(allowed.Contains))
        {
            var file = await files.GetByIdAsync(id, cancellationToken);
            if (file is null || !ImageTypes.Contains(file.ContentType) || total + file.SizeBytes > MaxBytes)
                continue;
            try
            {
                // Member exports are exempt. Guests pay the same allowance as a shared file download.
                await using var stream = guest
                    ? (await downloads.OpenAsync(file, member: false, cancellationToken)).Content
                    : await store.OpenReadAsync(file, cancellationToken);
                using var buffer = new MemoryStream((int)Math.Min(file.SizeBytes, MaxBytes));
                await stream.CopyToAsync(buffer, cancellationToken);
                if (total + buffer.Length > MaxBytes)
                    continue;
                total += buffer.Length;
                images[id] = new CollabExportImage(file.ContentType, buffer.ToArray());
            }
            catch (StorageUnavailableException ex)
            {
                logger.LogWarning("Couldn't read file {FileId} for a DOCX export; it becomes a placeholder: {Message}", id, ex.Message);
            }
        }
        return images;
    }
}
