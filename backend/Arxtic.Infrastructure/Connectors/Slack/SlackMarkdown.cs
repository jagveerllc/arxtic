using System.Text;
using System.Text.RegularExpressions;

namespace Arxtic.Infrastructure.Connectors.Slack;

/// <summary>
/// Slack's mrkdwn as Markdown (CONTRACTS C38.2).
/// <list type="bullet">
/// <item>Links <c>&lt;url|text&gt;</c> become <c>[text](url)</c> for http, https and mailto; other schemes keep only
/// their text.</item>
/// <item>Mentions <c>&lt;@U…&gt;</c> become <c>@display name</c> (from <see cref="Names"/>, never an email address),
/// channels <c>&lt;#C…|name&gt;</c> become <c>#name</c>, and <c>&lt;!here&gt;</c>, <c>&lt;!channel&gt;</c>,
/// <c>&lt;!everyone&gt;</c>, user groups and dates their text.</item>
/// <item>Marks: <c>*bold*</c>, <c>_italic_</c>, <c>~strike~</c>; code spans and blocks are kept as they are.</item>
/// <item>Slack's escapes (<c>&amp;amp;</c>, <c>&amp;lt;</c>, <c>&amp;gt;</c>) are decoded.</item>
/// </list>
/// </summary>
public static partial class SlackMarkdown
{
    private const char Open = '';
    private const char Close = '';

    [GeneratedRegex("```[\\s\\S]*?```|`[^`\\n]+`", RegexOptions.CultureInvariant)]
    private static partial Regex Code();

    [GeneratedRegex("<([^<>\\n]{1,2000})>", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex("(?<![\\w*])\\*(?=\\S)([^*\\n]*?\\S)\\*(?![\\w*])", RegexOptions.CultureInvariant)]
    private static partial Regex Bold();

    [GeneratedRegex("(?<![\\w_])_(?=\\S)([^_\\n]*?\\S)_(?![\\w_])", RegexOptions.CultureInvariant)]
    private static partial Regex Italic();

    [GeneratedRegex("(?<![\\w~])~(?=\\S)([^~\\n]*?\\S)~(?![\\w~])", RegexOptions.CultureInvariant)]
    private static partial Regex Strike();

    /// <summary>The user IDs mentioned in <paramref name="text"/> (<c>&lt;@U…&gt;</c>).</summary>
    public static IEnumerable<string> Mentions(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : Token().Matches(text).Select(m => m.Groups[1].Value).Where(t => t.StartsWith('@'))
                .Select(t => t[1..].Split('|')[0]).Where(id => id.Length is > 0 and <= 30);

    /// <summary><paramref name="text"/> as Markdown; <paramref name="names"/> gives a person's display name by user ID, or null.</summary>
    public static string ToMarkdown(string? text, Func<string, string?> names) => Convert(text, names, plain: false);

    /// <summary><paramref name="text"/> as plain text (an item's title): links as their text, no marks.</summary>
    public static string ToPlainText(string? text, Func<string, string?> names) => Convert(text, names, plain: true);

    private static string Convert(string? text, Func<string, string?> names, bool plain)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        // The placeholders' own characters never come from Slack.
        text = text.Replace(Open.ToString(), "", StringComparison.Ordinal).Replace(Close.ToString(), "", StringComparison.Ordinal);
        var kept = new List<string>();
        string Keep(string markdown)
        {
            kept.Add(markdown);
            return $"{Open}{kept.Count - 1}{Close}";
        }

        // Code first: nothing inside it is a mark or a token, only Slack's escapes are undone.
        var work = Code().Replace(text, m => Keep(Decode(plain ? m.Value.Trim('`').Trim('\n') : m.Value)));
        work = Token().Replace(work, m => Keep(Token(m.Groups[1].Value, names, plain)));
        work = Bold().Replace(work, plain ? "$1" : "**$1**");
        work = Italic().Replace(work, plain ? "$1" : "*$1*");
        work = Strike().Replace(work, plain ? "$1" : "~~$1~~");
        work = Decode(work);

        var result = new StringBuilder(work.Length);
        for (var i = 0; i < work.Length; i++)
        {
            var close = work[i] == Open ? work.IndexOf(Close, i) : -1;
            if (close > i && int.TryParse(work.AsSpan(i + 1, close - i - 1), out var index) && index < kept.Count)
            {
                result.Append(kept[index]);
                i = close;
            }
            else if (work[i] is not (Open or Close))
                result.Append(work[i]);
        }
        return result.ToString();
    }

    /// <summary>One <c>&lt;…&gt;</c> token as Markdown.</summary>
    private static string Token(string token, Func<string, string?> names, bool plain)
    {
        var bar = token.IndexOf('|');
        var target = bar < 0 ? token : token[..bar];
        var label = bar < 0 ? null : Decode(token[(bar + 1)..]);
        switch (target.FirstOrDefault())
        {
            case '@':
                var user = target[1..];
                return "@" + (names(user) ?? (string.IsNullOrWhiteSpace(label) || label.Contains('@') ? user : label.TrimStart('@')));
            case '#':
                return "#" + (string.IsNullOrWhiteSpace(label) ? target[1..] : label);
            case '!':
                var special = target[1..];
                if (special is "here" or "channel" or "everyone")
                    return "@" + special;
                if (special.StartsWith("subteam^", StringComparison.Ordinal))
                    return string.IsNullOrWhiteSpace(label) ? "@group" : "@" + label.TrimStart('@');
                return label ?? string.Empty;
        }
        var url = Decode(target);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
        {
            if (plain)
                return string.IsNullOrWhiteSpace(label) ? (uri.Scheme == "mailto" ? uri.OriginalString[7..] : url) : label;
            var destination = url.Any(c => c is ' ' or '(' or ')' or '<' or '>') ? $"<{url.Replace("<", "%3C").Replace(">", "%3E")}>" : url;
            if (string.IsNullOrWhiteSpace(label))
                return uri.Scheme == "mailto" ? $"[{EscapeLinkText(uri.OriginalString[7..])}]({destination})" : $"<{url}>";
            return $"[{EscapeLinkText(label)}]({destination})";
        }
        return label ?? url;
    }

    private static string Decode(string text) =>
        text.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);

    private static string EscapeLinkText(string text) => text.Replace("[", "\\[").Replace("]", "\\]");
}
