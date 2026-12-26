using System.Text;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// The file types uploads accept, decided from the bytes rather than the client's claim: PNG, JPEG, GIF and WebP
/// images and PDF by their signatures; plain text, Markdown and CSV when the bytes are UTF-8 without NUL characters
/// and the name or claimed type says which. Anything else, SVG included (it can carry script), is refused.
/// </summary>
public static class FileTypes
{
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Gif = "image/gif";
    public const string Webp = "image/webp";
    public const string Pdf = "application/pdf";
    public const string PlainText = "text/plain";
    public const string Markdown = "text/markdown";
    public const string Csv = "text/csv";

    public static readonly IReadOnlyList<string> Allowed = [Png, Jpeg, Gif, Webp, Pdf, PlainText, Markdown, Csv];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The content type to store and serve, or null when the file isn't one of <see cref="Allowed"/>.</summary>
    public static string? Detect(ReadOnlySpan<byte> content, string? claimedType, string fileName)
    {
        if (StartsWith(content, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return Png;
        if (StartsWith(content, [0xFF, 0xD8, 0xFF]))
            return Jpeg;
        if (StartsWith(content, "GIF87a"u8) || StartsWith(content, "GIF89a"u8))
            return Gif;
        if (content.Length >= 12 && StartsWith(content, "RIFF"u8) && content[8..12].SequenceEqual("WEBP"u8))
            return Webp;
        if (StartsWith(content, "%PDF-"u8))
            return Pdf;

        var textType = TextTypeOf(claimedType, fileName);
        return textType is not null && IsUtf8Text(content) ? textType : null;
    }

    /// <summary>Whether the bytes are UTF-8 (a BOM allowed) with no NUL characters.</summary>
    public static bool IsUtf8Text(ReadOnlySpan<byte> content)
    {
        if (content.IndexOf((byte)0) >= 0)
            return false;
        try
        {
            StrictUtf8.GetCharCount(content);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string? TextTypeOf(string? claimedType, string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var claimed = claimedType?.Split(';')[0].Trim().ToLowerInvariant();
        return extension switch
        {
            ".md" or ".markdown" => Markdown,
            ".csv" => Csv,
            ".txt" => PlainText,
            _ => claimed is Markdown or Csv or PlainText ? claimed : null
        };
    }

    private static bool StartsWith(ReadOnlySpan<byte> content, ReadOnlySpan<byte> prefix) => content.StartsWith(prefix);
}
