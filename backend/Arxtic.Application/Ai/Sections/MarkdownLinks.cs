using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// The links in patch Markdown, for <c>UnsupportedLink</c> (CONTRACTS C8), with character references decoded as the
/// document decodes them. It errs toward more: inline link and image destinations, reference definitions (in lists
/// and quotes too), autolinks, and bare web, protocol-relative (<c>//host</c>) and mail addresses, wherever they are
/// (code and diagram sources included), so a link the document or a diagram would show is never missed.
/// </summary>
internal static partial class MarkdownLinks
{
    public static IReadOnlyList<string> In(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return [];
        markdown = CharacterReferences.Decode(markdown);
        var links = new List<string>();
        for (var i = 0; i + 1 < markdown.Length; i++)
        {
            if (markdown[i] == '\\')
            {
                i++;
                continue;
            }
            if (markdown[i] == ']' && markdown[i + 1] == '(' && VisibleText.Closing(markdown, i + 1, '(', ')') is { } close)
                links.Add(Destination(markdown[(i + 2)..close]));
        }
        foreach (Match match in ReferenceDefinition().Matches(markdown))
            links.Add(match.Groups["d"].Value);
        foreach (Match match in Autolink().Matches(markdown))
            links.Add(match.Groups["d"].Value);
        foreach (Match match in BareAddress().Matches(markdown))
            links.Add(TrimToken(match.Value));
        return links.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What links a set of texts supports (the replaced block, verified quotes, cited sources' text and URLs, the
    /// entries to add). Links compare as whole URL tokens: web addresses by host (case-insensitive, IDN-normalized),
    /// port, path (dot segments resolved, a trailing slash ignored) and query, whatever the scheme (<c>http</c>,
    /// <c>https</c>, protocol-relative or <c>www.</c>), and the fragment ignored; mail addresses case-insensitively;
    /// anything else (a <c>#fragment</c>, an <c>arxtic-*:</c> reference) as an exact token. So a prefix of a supported
    /// address, or another host, isn't supported.
    /// </summary>
    public sealed class Support
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);

        public Support(IEnumerable<string?> texts)
        {
            foreach (var raw in texts)
            {
                if (string.IsNullOrEmpty(raw))
                    continue;
                var text = CharacterReferences.Decode(raw);
                foreach (Match match in BareAddress().Matches(text))
                {
                    if (Key(TrimToken(match.Value)) is { } key)
                        _keys.Add(key);
                }
                foreach (var token in TokenSeparator().Split(text))
                {
                    var trimmed = TrimToken(token);
                    if (trimmed.Length == 0)
                        continue;
                    _tokens.Add(trimmed);
                    if (Key(trimmed) is { } key)
                        _keys.Add(key);
                }
            }
        }

        public bool Supports(string link)
        {
            var trimmed = link.Trim().Trim('<', '>');
            return Key(trimmed) is { } key ? _keys.Contains(key) : _tokens.Contains(trimmed);
        }
    }

    /// <summary>
    /// What a link is compared by: <c>web|host|port|path|query</c> for a web address (with or without a scheme),
    /// <c>mail|address</c> for a mail address; null for anything else.
    /// </summary>
    internal static string? Key(string link)
    {
        var text = link.Trim();
        if (text.StartsWith("//", StringComparison.Ordinal))
            text = "https:" + text;
        else if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text;
        else if (!text.Contains(':', StringComparison.Ordinal) && Email().IsMatch(text))
            text = "mailto:" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return null;
        if (uri.Scheme is "http" or "https")
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            var port = uri.IsDefaultPort ? "" : uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return $"web|{uri.IdnHost.ToLowerInvariant()}|{port}|{path}|{uri.Query}";
        }
        if (uri.Scheme == "mailto")
        {
            var address = text[(text.IndexOf(':', StringComparison.Ordinal) + 1)..];
            var query = address.IndexOf('?', StringComparison.Ordinal);
            return "mail|" + (query < 0 ? address : address[..query]).ToLowerInvariant();
        }
        return null;
    }

    /// <summary>A token without the punctuation that ends a sentence around it, or Markdown emphasis.</summary>
    private static string TrimToken(string token) =>
        token.Trim().TrimEnd('.', ',', ':', ';', '!', '?', '*', '_', '~').TrimStart('*', '_', '~');

    /// <summary>The destination of an inline link's <c>(destination "title")</c>: in angle brackets, or up to a space.</summary>
    private static string Destination(string inner)
    {
        var text = inner.TrimStart();
        if (text.StartsWith('<'))
        {
            var end = text.IndexOf('>', StringComparison.Ordinal);
            return end > 0 ? text[1..end] : text[1..];
        }
        var space = text.IndexOfAny([' ', '\t', '\n']);
        return space < 0 ? text : text[..space];
    }

    [GeneratedRegex(@"^(?:[ \t]*(?:>|(?:[-*+]|\d{1,9}[.)])(?=[ \t]|$)))*[ \t]*\[(?:[^\]\\]|\\.)+\]:[ \t]*(?:<(?<d>[^>\n]*)>|(?<d>\S+))", RegexOptions.Multiline)]
    private static partial Regex ReferenceDefinition();

    [GeneratedRegex(@"<(?<d>[A-Za-z][A-Za-z0-9+.\-]{1,31}:[^\s<>]*|[^\s<>@]+@[^\s<>@]+)>")]
    private static partial Regex Autolink();

    /// <summary>
    /// A bare address: a web, ftp or mail URL, a <c>www.</c> address, a protocol-relative <c>//host</c> address (not
    /// the <c>//</c> of a URL or a path), or a mail address.
    /// </summary>
    [GeneratedRegex(@"(?:\b(?:https?|ftp|mailto):|\bwww\.|(?<![\w:/.\-])//(?=[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+))[^\s<>\[\]()""'`|]+|[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex BareAddress();

    /// <summary>What separates tokens in a support text: whitespace, brackets, quotes and pipes.</summary>
    [GeneratedRegex(@"[\s<>\[\]()""'`|{}]+")]
    private static partial Regex TokenSeparator();

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+$")]
    private static partial Regex Email();
}
