using System.Net;
using System.Text;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// Search snippets as HTML that holds nothing but <c>&lt;mark&gt;</c> tags. PostgreSQL's <c>ts_headline</c> wraps hits
/// in <see cref="Start"/> and <see cref="Stop"/>, two private-use characters; everything else in the text is
/// HTML-encoded, and only then do the markers become tags.
/// </summary>
public static class SearchSnippet
{
    public const char Start = '';
    public const char Stop = '';

    /// <summary>The <c>ts_headline</c> options: the markers, and a short excerpt of up to two fragments.</summary>
    public static readonly string HeadlineOptions =
        $"StartSel={Start}, StopSel={Stop}, MaxWords=30, MinWords=12, ShortWord=2, MaxFragments=2, FragmentDelimiter=\" … \"";

    public static string ToHtml(string? headline)
    {
        if (string.IsNullOrEmpty(headline))
            return string.Empty;

        var html = new StringBuilder(headline.Length + 32);
        var open = false;
        var text = new StringBuilder();
        foreach (var c in headline)
        {
            if (c is not (Start or Stop))
            {
                text.Append(c);
                continue;
            }
            Flush();
            // A marker that is already in the document's text can't open a second mark or close one that isn't open.
            if (c == Start && !open)
            {
                html.Append("<mark>");
                open = true;
            }
            else if (c == Stop && open)
            {
                html.Append("</mark>");
                open = false;
            }
        }
        Flush();
        if (open)
            html.Append("</mark>");
        return html.ToString();

        void Flush()
        {
            html.Append(WebUtility.HtmlEncode(text.ToString()));
            text.Clear();
        }
    }
}
