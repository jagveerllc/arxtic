using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Jagveer.Platform.Runtime.Outbound;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// A Google Doc or Sheet that anyone with the link can open, read as a web page source without a sign-in. The address
/// people copy opens an app that needs JavaScript, so the file's export is read instead: a Doc as Markdown, a Sheet as
/// CSV, only the tab and the cells the link names ("Get link to this range"). A file published to the web
/// (<c>/d/e/…/pub</c>) is an ordinary page.
/// </summary>
internal static partial class GooglePublicFile
{
    public const string NotPublic =
        "Google doesn't show that file without a sign-in. Share it with anyone who has the link, or read it through a Google Drive source.";

    [GeneratedRegex("^/(document|spreadsheets)(?:/u/[0-9]+)?/d/([A-Za-z0-9_-]{15,200})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FilePath();

    /// <summary>Where Google exports the file that <paramref name="link"/> opens, or null when it's another page.</summary>
    public static string? ExportOf(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri is not { Scheme: "https", Host: "docs.google.com" }
            || FilePath().Match(uri.AbsolutePath) is not { Success: true } file)
            return null;
        var kind = file.Groups[1].Value;
        // Google writes the tab and the cells after the #, and the tab after the ? too.
        var named = HttpUtility.ParseQueryString($"{uri.Query.TrimStart('?')}&{uri.Fragment.TrimStart('#')}");
        var part = string.Concat((kind == "document" ? new[] { "tab" } : ["gid", "range"])
            .Select(name => (Name: name, Value: named.GetValues(name)?[^1])).Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => $"&{p.Name}={Uri.EscapeDataString(p.Value!)}"));
        return $"https://docs.google.com/{kind}/d/{file.Groups[2].Value}/export?format={(kind == "document" ? "md" : "csv")}{part}";
    }

    public static bool IsRefusal(OutboundResponse response) =>
        response.Url.Host == "accounts.google.com" || response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
}
