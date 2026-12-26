using System.Text;
using System.Text.RegularExpressions;
using Arxtic.Application.Documents.Files;

namespace Arxtic.Application.Archives;

/// <summary>Names and paths inside an archive (C48.1, C48.2).</summary>
public static partial class ArchivePaths
{
    /// <summary>The longest folder or file name an export writes, before its extension.</summary>
    public const int MaxNameLength = 120;

    /// <summary>How an import compares paths: links between exported files often differ from the files in case.</summary>
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// A name safe as one path segment on every system: no separators, no characters Windows refuses, no control or
    /// format characters, no leading or trailing dots or spaces, not a reserved device name, at most
    /// <paramref name="maxLength"/> characters; <paramref name="fallback"/> when nothing is left.
    /// </summary>
    public static string Segment(string? name, string fallback, int maxLength = MaxNameLength)
    {
        var flat = (name ?? string.Empty).Replace('/', '-').Replace('\\', '-');
        var cleaned = FileNames.Clean(flat, fallback, maxLength).TrimEnd('.', ' ');
        if (cleaned.Length == 0)
            cleaned = fallback;
        return ReservedName().IsMatch(cleaned) ? "_" + cleaned : cleaned;
    }

    /// <summary>
    /// <paramref name="name"/> (with <paramref name="extension"/>), or <c>name 2</c>, <c>name 3</c>… when a name in
    /// <paramref name="taken"/> already differs from it only in case; adds the one it returns.
    /// </summary>
    public static string Unique(string name, string extension, ISet<string> taken)
    {
        var candidate = name + extension;
        for (var n = 2; !taken.Add(candidate); n++)
            candidate = $"{name} {n}{extension}";
        return candidate;
    }

    /// <summary>A relative path from the file at <paramref name="from"/> to <paramref name="to"/> (both archive paths), each segment URL-encoded.</summary>
    public static string Relative(string from, string to)
    {
        var fromDirectory = from.Split('/')[..^1];
        var target = to.Split('/');
        var common = 0;
        while (common < fromDirectory.Length && common < target.Length - 1 && fromDirectory[common] == target[common])
            common++;
        var parts = Enumerable.Repeat("..", fromDirectory.Length - common).Concat(target[common..].Select(Uri.EscapeDataString));
        return string.Join('/', parts);
    }

    /// <summary>
    /// The archive path a relative reference in the file at <paramref name="from"/> points to: its fragment and query
    /// dropped, percent-decoded, resolved against the file's folder; null when it leaves the archive or isn't a path.
    /// </summary>
    public static string? Resolve(string from, string target)
    {
        var bare = target;
        var cut = bare.IndexOfAny(['#', '?']);
        if (cut >= 0)
            bare = bare[..cut];
        if (bare.Length == 0)
            return null;
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(bare);
        }
        catch (UriFormatException)
        {
            return null;
        }
        if (decoded.Any(char.IsControl))
            return null;
        var segments = from.Split('/')[..^1].ToList();
        foreach (var segment in decoded.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    /// <summary>The file name of an archive path without its extension.</summary>
    public static string BaseName(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>The lower-cased extension of an archive path, with its dot (<c>.md</c>), or empty.</summary>
    public static string Extension(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[dot..].ToLowerInvariant() : string.Empty;
    }

    /// <summary>
    /// A document title from a file name: the extension dropped, and the 32-hex page id Notion appends
    /// (<c>Roadmap 1a2b…</c>) too.
    /// </summary>
    public static string TitleFromFileName(string path)
    {
        var name = NotionId().Replace(BaseName(path), string.Empty).Trim();
        return name.Length == 0 ? BaseName(path) : name;
    }

    /// <summary>A file name for a message: the path's last segment.</summary>
    public static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    internal static string Join(params string[] segments)
    {
        var builder = new StringBuilder();
        foreach (var segment in segments.Where(s => s.Length > 0))
        {
            if (builder.Length > 0)
                builder.Append('/');
            builder.Append(segment);
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedName();

    [GeneratedRegex(@"\s+[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotionId();
}
