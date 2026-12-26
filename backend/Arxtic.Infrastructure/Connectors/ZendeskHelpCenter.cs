using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Arxtic.Application.Connectors;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// A public Zendesk help center read as a feed of its articles, the newest first, without a sign-in: all of it, or the
/// section or category its address names (<c>https://support.example.com/hc/en-us/sections/123-Release-notes</c>).
/// </summary>
internal static partial class ZendeskHelpCenter
{
    /// <summary>A hundred articles come with their whole text, about 15 KB each.</summary>
    public const int MaxBytes = 6_000_000;

    [GeneratedRegex("^/hc(?:/([a-z]{2,3}(?:-[a-z0-9]{2,8})*))?(?:/(sections|categories)/([0-9]{1,20})[^/]*)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HelpPath();

    /// <summary>Where the articles behind <paramref name="address"/> are listed, or null when it's no help center's.</summary>
    public static string? ArticlesOf(string address, int maxItems)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || HelpPath().Match(uri.AbsolutePath) is not { Success: true } path)
            return null;
        var locale = path.Groups[1].Success ? $"/{path.Groups[1].Value.ToLowerInvariant()}" : "";
        var part = path.Groups[2].Success ? $"/{path.Groups[2].Value.ToLowerInvariant()}/{path.Groups[3].Value}" : "";
        return $"{uri.GetLeftPart(UriPartial.Authority)}/api/v2/help_center{locale}{part}/articles.json?sort_by=created_at&sort_order=desc&per_page={maxItems}";
    }

    /// <summary>The answer as an Atom feed, so that articles are read as any feed's entries are.</summary>
    public static string ToFeed(string json)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        try
        {
            using var answer = JsonDocument.Parse(json);
            return new XElement(atom + "feed", new XElement(atom + "title", "Help center articles"),
                answer.RootElement.GetProperty("articles").EnumerateArray().Select(article => new XElement(atom + "entry",
                    new XElement(atom + "id", article.GetProperty("id").GetInt64()),
                    new XElement(atom + "title", Text(article, "title")),
                    new XElement(atom + "link", new XAttribute("href", Text(article, "html_url"))),
                    new XElement(atom + "published", Text(article, "created_at")),
                    // updated_at also moves with every vote.
                    new XElement(atom + "updated", Text(article, "edited_at")),
                    new XElement(atom + "summary", Text(article, "body"))))).ToString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SourceReadException("That address has no public Zendesk help center.", ex);
        }
    }

    private static string Text(JsonElement article, string name) =>
        article.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? string.Concat(value.GetString()!.EnumerateRunes().Where(r => !r.IsBmp || XmlConvert.IsXmlChar((char)r.Value)))
            : "";
}
