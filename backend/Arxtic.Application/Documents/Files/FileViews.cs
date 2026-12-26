using System.Globalization;
using System.Text;

namespace Arxtic.Application.Documents.Files;

/// <summary>An uploaded file (CONTRACTS C12 <c>FileRef</c>). <see cref="Url"/> is the API route that serves it.</summary>
public sealed record FileRefView(Guid Id, string Url, string Name, string ContentType, long Size)
{
    public static string UrlFor(string workspaceSlug, Guid fileId) => $"/api/workspaces/{workspaceSlug}/files/{fileId}";
}

/// <summary>A file to send: its bytes, type and name, and whether a browser may show it inline.</summary>
public sealed record FileDownload(Stream Content, string ContentType, string FileName, long Size, bool Inline);

public static class FileNames
{
    /// <summary>
    /// A file name safe to keep and to send back: no directories, no control, format (bidi overrides, zero-width
    /// characters) or path characters, at most <paramref name="maxLength"/> characters (keeping the extension), and
    /// <paramref name="fallback"/> when nothing is left.
    /// </summary>
    public static string Clean(string? name, string fallback, int maxLength = Domain.Documents.DocumentFile.MaxNameLength)
    {
        var bare = (name ?? string.Empty).Replace('\\', '/');
        bare = bare[(bare.LastIndexOf('/') + 1)..];
        var cleaned = new StringBuilder(bare.Length);
        foreach (var rune in bare.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format)
                continue;
            if (category == UnicodeCategory.Control || rune.Value is '"' or '<' or '>' or ':' or '|' or '?' or '*')
                cleaned.Append('_');
            else
                cleaned.Append(rune.ToString());
        }
        var result = cleaned.ToString().Trim().Trim('.').Trim();
        if (result.Length == 0)
            return fallback;
        return Shorten(result, maxLength);
    }

    /// <summary>
    /// <paramref name="name"/> with an extension that matches <paramref name="contentType"/>, so a saved file opens as
    /// what it is: a binary type's extension replaces any other (<c>page.html</c> holding a PNG becomes
    /// <c>page.png</c>); a text file keeps <c>.txt</c>, <c>.md</c>, <c>.markdown</c> or <c>.csv</c> and otherwise gets
    /// <c>.txt</c> appended (<c>run.bat</c> becomes <c>run.bat.txt</c>).
    /// </summary>
    public static string WithExtensionFor(string name, string contentType, int maxLength = Domain.Documents.DocumentFile.MaxNameLength)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (BinaryExtensions.TryGetValue(contentType, out var binary))
        {
            if (binary.Accepted.Contains(extension))
                return name;
            var stem = extension.Length > 0 ? name[..^extension.Length] : name;
            return Shorten((stem.Length > 0 ? stem : "file") + binary.Default, maxLength);
        }

        return TextExtensions.Contains(extension) ? name : Shorten(name + ".txt", maxLength);
    }

    private static readonly Dictionary<string, (string Default, string[] Accepted)> BinaryExtensions = new()
    {
        [FileTypes.Png] = (".png", [".png"]),
        [FileTypes.Jpeg] = (".jpg", [".jpg", ".jpeg"]),
        [FileTypes.Gif] = (".gif", [".gif"]),
        [FileTypes.Webp] = (".webp", [".webp"]),
        [FileTypes.Pdf] = (".pdf", [".pdf"])
    };

    private static readonly string[] TextExtensions = [".txt", ".md", ".markdown", ".csv"];

    /// <summary>Cuts the stem (never inside a surrogate pair), keeping a short extension.</summary>
    private static string Shorten(string name, int maxLength)
    {
        if (name.Length <= maxLength)
            return name;
        var extension = Path.GetExtension(name);
        return extension.Length is > 0 and <= 10
            ? TextCut.Prefix(name[..^extension.Length], maxLength - extension.Length) + extension
            : TextCut.Prefix(name, maxLength);
    }
}
