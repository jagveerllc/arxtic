using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Google;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// Google's Drive v3 and Sheets v4 in memory, for the connector's tests: the answers have the shapes of
/// <c>test/connector-stub/fixtures/google/</c> (<see cref="GoogleFixtureTests"/> checks the keys), with the same state
/// as the stub's <c>google</c> provider. Every request is recorded; <see cref="Fail"/> injects an answer for a path.
/// </summary>
public sealed class FakeGoogle
{
    public const string Api = "https://www.googleapis.com";
    public const string SheetsApi = "https://sheets.googleapis.com";
    public const string Token = "ya29.project-token";

    public List<FakeDriveFile> Files { get; } = [];

    /// <summary>Every request: method, path and query, and its headers.</summary>
    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> Paths => Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();

    /// <summary>The bearer token the API accepts (the project's, or a refreshed one).</summary>
    public HashSet<string> ValidTokens { get; } = [Token];

    /// <summary>The projects' Google accounts, with the files picked for each.</summary>
    public FakeOutsideAccounts Accounts { get; } = new();

    /// <summary>Someone picked every file there is for the project.</summary>
    public OutsideAccount Pick(Guid projectId, string accountId = "google-user-1") => Pick(projectId, accountId, [.. Files.Select(f => f.Id)]);

    public OutsideAccount Pick(Guid projectId, string accountId, params string[] files) =>
        Accounts.Add(projectId, ConnectorType.GoogleDrive, accountId, signedIn: true,
            details: PickedFiles.Add(null, [.. files.Select(id => new PickedFile(id, "A file", GoogleDriveReader.DocMime, DateTimeOffset.UnixEpoch))], _ => false));

    private readonly List<(string PathContains, Func<HttpResponseMessage> Answer, int Times)> _failures = [];

    /// <summary>The next <paramref name="times"/> requests whose path and query contain <paramref name="pathContains"/> get <paramref name="answer"/>.</summary>
    public FakeGoogle Fail(string pathContains, Func<HttpResponseMessage> answer, int times = 1)
    {
        _failures.Add((pathContains, answer, times));
        return this;
    }

    public FakeDriveFile Add(FakeDriveFile file)
    {
        Files.Add(file);
        return file;
    }

    public HttpMessageHandler Handler => new FakeHttpMessageHandler(Answer);

    /// <summary>A connector reading through this fake with <paramref name="credentials"/>.</summary>
    public GoogleDriveConnector Connector(
        ICredentialAccess credentials, GoogleOptions? options = null, IDocumentParser? parser = null)
    {
        var opts = Options.Create(options ?? Configured());
        return new GoogleDriveConnector(
            ApiFor(credentials, opts), new GoogleDriveReader(parser ?? new FakeDocumentParser()),
            opts);
    }

    public GoogleApi ApiFor(ICredentialAccess credentials, IOptions<GoogleOptions> options) =>
        new(TestOutbound.On(() => Handler), Accounts, credentials, TimeProvider.System, options);

    public static GoogleOptions Configured() => new() { ClientId = "client-1.apps.example", ClientSecret = "secret-1" };

    public static FakeCredentialAccess Credentials(Guid projectId, string token = Token) =>
        new FakeCredentialAccess().With(projectId, ConnectorType.GoogleDrive, token, CredentialKind.OAuth, accountId: "google-sub-1");

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        Requests.Add(request);
        var uri = request.RequestUri!;
        var pathAndQuery = uri.PathAndQuery;
        for (var i = 0; i < _failures.Count; i++)
        {
            var (contains, answer, times) = _failures[i];
            if (!Uri.UnescapeDataString(pathAndQuery).Contains(contains, StringComparison.Ordinal) && !pathAndQuery.Contains(contains, StringComparison.Ordinal))
                continue;
            _failures[i] = (contains, answer, times - 1);
            if (times - 1 <= 0)
                _failures.RemoveAt(i);
            return answer();
        }

        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || !ValidTokens.Contains(auth.Parameter ?? ""))
            return Fixture(HttpStatusCode.Unauthorized, "error-401.json");

        var query = HttpUtility.ParseQueryString(uri.Query);
        var path = uri.AbsolutePath;
        var host = uri.GetLeftPart(UriPartial.Authority);
        if (host == SheetsApi && Regex.Match(path, "^/v4/spreadsheets/([^/]+)(?:/values/(.+))?$") is { Success: true } sheets)
            return Spreadsheet(Uri.UnescapeDataString(sheets.Groups[1].Value), sheets.Groups[2].Success ? Uri.UnescapeDataString(sheets.Groups[2].Value) : null);
        if (host != Api)
            return Json(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Not here."}}""");
        if (Regex.Match(path, "^/drive/v3/files/([^/]+)(/export)?$") is { Success: true } file)
        {
            var id = Uri.UnescapeDataString(file.Groups[1].Value);
            var found = Files.FirstOrDefault(f => f.Id == id && f.Access != "none");
            if (found is null)
                return NotFound(id);
            if (file.Groups[2].Success)
                return Export(found, query["mimeType"] ?? "");
            if (query["alt"] == "media")
                return Media(found, request);
            return Json(HttpStatusCode.OK, Select(found.Resource(), query["fields"]).ToJsonString());
        }
        return Json(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Not here."}}""");
    }

    private static JsonObject Select(JsonObject resource, string? fields)
    {
        var keys = fields is null ? ["kind", "id", "name", "mimeType"] : fields.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var selected = new JsonObject();
        foreach (var key in keys)
        {
            if (resource.TryGetPropertyValue(key, out var value))
                selected[key] = value?.DeepClone();
        }
        return selected;
    }

    private static HttpResponseMessage Media(FakeDriveFile file, HttpRequestMessage request)
    {
        if (file.MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
            return DriveError(HttpStatusCode.Forbidden, "fileNotDownloadable", "Only files with binary content can be downloaded.");
        if (file.Access == "noDownload")
            return DriveError(HttpStatusCode.Forbidden, "cannotDownloadFile", "The user does not have sufficient permissions for this file.");
        var bytes = file.Bytes;
        if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: { } from } range)
        {
            var to = Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
            var part = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes[(int)from..((int)to + 1)]) };
            part.Content.Headers.ContentType = new MediaTypeHeaderValue(file.MimeType) { CharSet = file.MimeType.StartsWith("text/") ? "utf-8" : null };
            part.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
            return part;
        }
        var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        answer.Content.Headers.ContentType = new MediaTypeHeaderValue(file.MimeType) { CharSet = file.MimeType.StartsWith("text/") ? "utf-8" : null };
        return answer;
    }

    private static HttpResponseMessage Export(FakeDriveFile file, string mimeType)
    {
        if (file.Access == "noDownload")
            return DriveError(HttpStatusCode.Forbidden, "cannotDownloadFile", "The user does not have sufficient permissions for this file.");
        return (file.MimeType, mimeType) switch
        {
            (GoogleDriveReader.DocMime, "text/markdown") => Text(file.Content ?? "", "text/markdown"),
            (GoogleDriveReader.DocMime, "text/plain") => Text(Regex.Replace(file.Content ?? "", "(?m)^#+ ", ""), "text/plain"),
            (GoogleDriveReader.DocMime, Application.Documents.Docx.DocxFiles.ContentType) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(file.Docx ?? Encoding.UTF8.GetBytes("not a real docx"))
                {
                    Headers = { ContentType = new MediaTypeHeaderValue(Application.Documents.Docx.DocxFiles.ContentType) }
                }
            },
            (GoogleDriveReader.SlidesMime, "text/plain") => Text(file.Content ?? "", "text/plain"),
            _ => DriveError(HttpStatusCode.BadRequest, "badRequest", "The requested conversion is not supported.")
        };
    }

    private HttpResponseMessage Spreadsheet(string id, string? range)
    {
        var file = Files.FirstOrDefault(f => f.Id == id && f.Access != "none");
        if (file is null)
            return Json(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""");
        if (range is null)
        {
            var sheets = new JsonArray(file.Sheets.Select((s, i) => (JsonNode)new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["sheetId"] = s.SheetId ?? i, ["title"] = s.Title, ["index"] = i, ["sheetType"] = "GRID",
                    ["gridProperties"] = new JsonObject { ["rowCount"] = 1000, ["columnCount"] = 26 }
                }
            }).ToArray());
            return Json(HttpStatusCode.OK, new JsonObject { ["sheets"] = sheets }.ToJsonString());
        }

        var match = Regex.Match(range, @"^'((?:[^']|'')*)'!([A-Z]+)(\d+):([A-Z]+)(\d+)$");
        var sheet = match.Success ? file.Sheets.FirstOrDefault(s => s.Title == match.Groups[1].Value.Replace("''", "'")) : null;
        if (sheet is null)
            return Fixture(HttpStatusCode.BadRequest, "sheets-error-400.json");
        int Column(string letters) => letters.Aggregate(0, (n, c) => n * 26 + (c - 'A' + 1));
        var (c1, r1, c2, r2) = (Column(match.Groups[2].Value), int.Parse(match.Groups[3].Value), Column(match.Groups[4].Value), int.Parse(match.Groups[5].Value));
        var rows = sheet.Rows.Skip(r1 - 1).Take(r2 - r1 + 1).Select(row => row.Skip(c1 - 1).Take(c2 - c1 + 1).ToArray()).ToList();
        var answer = new JsonObject { ["range"] = range, ["majorDimension"] = "ROWS" };
        if (rows.Count > 0)
            answer["values"] = new JsonArray(rows.Select(r => (JsonNode)new JsonArray(r.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray())).ToArray());
        return Json(HttpStatusCode.OK, answer.ToJsonString());
    }

    public static HttpResponseMessage NotFound(string id) =>
        DriveError(HttpStatusCode.NotFound, "notFound", $"File not found: {id}.", ("location", "fileId"), ("locationType", "parameter"));

    public static HttpResponseMessage DriveError(HttpStatusCode status, string reason, string message, params (string Key, string Value)[] extra)
    {
        var detail = new JsonObject { ["message"] = message, ["domain"] = "global", ["reason"] = reason };
        foreach (var (key, value) in extra)
            detail[key] = value;
        return Json(status, new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = (int)status, ["message"] = message, ["errors"] = new JsonArray(detail) }
        }.ToJsonString());
    }

    public static HttpResponseMessage RateLimited(int? retryAfterSeconds)
    {
        var answer = Json(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"Too many requests.","status":"RESOURCE_EXHAUSTED"}}""");
        if (retryAfterSeconds is { } seconds)
            answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return answer;
    }

    public static HttpResponseMessage Fixture(HttpStatusCode status, string name) =>
        Json(status, File.ReadAllText(FixturePath(name)));

    public static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "google", name);

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string text, string mediaType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mediaType) };
}

/// <summary>A file in <see cref="FakeGoogle"/>, as the stub's state holds one.</summary>
public sealed class FakeDriveFile(string id, string name, string mimeType, string version = "1")
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public string MimeType { get; } = mimeType;
    public string Version { get; set; } = version;
    public string? Content { get; set; }
    public byte[]? Binary { get; set; }
    public byte[]? Docx { get; set; }
    public List<FakeSheet> Sheets { get; } = [];
    public bool Trashed { get; set; }
    /// <summary>"none" (Drive's 404) or "noDownload" (403 cannotDownloadFile).</summary>
    public string? Access { get; set; }
    public DateTimeOffset CreatedTime { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public DateTimeOffset ModifiedTime { get; set; } = new(2026, 1, 1, 0, 0, 1, TimeSpan.Zero);
    /// <summary>The size Drive reports; the content's when null.</summary>
    public long? ReportedSize { get; set; }

    public byte[] Bytes => Binary ?? Encoding.UTF8.GetBytes(Content ?? "");

    /// <summary>A new version, as an edit in Google makes.</summary>
    public FakeDriveFile Edit(string content)
    {
        Content = content;
        Version = (long.Parse(Version) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        ModifiedTime = ModifiedTime.AddMinutes(1);
        return this;
    }

    public JsonObject Resource()
    {
        var link = MimeType switch
        {
            GoogleDriveReader.DocMime => $"https://docs.google.com/document/d/{Id}/edit?usp=drivesdk",
            GoogleDriveReader.SheetMime => $"https://docs.google.com/spreadsheets/d/{Id}/edit?usp=drivesdk",
            _ => $"https://drive.google.com/file/d/{Id}/view?usp=drivesdk"
        };
        var resource = new JsonObject
        {
            ["kind"] = "drive#file", ["id"] = Id, ["name"] = Name, ["mimeType"] = MimeType, ["trashed"] = Trashed,
            ["webViewLink"] = link, ["version"] = Version,
            ["createdTime"] = CreatedTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["modifiedTime"] = ModifiedTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        };
        if (!MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
            resource["size"] = (ReportedSize ?? Bytes.LongLength).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return resource;
    }
}

public sealed record FakeSheet(string Title, string[][] Rows, long? SheetId = null);

/// <summary>Parses "PDFs" by reading their bytes as text, and records what it was given.</summary>
public sealed class FakeDocumentParser : IDocumentParser
{
    public List<(string FileName, string? ContentType, int Bytes)> Parsed { get; } = [];

    public async Task<DocumentParseResult> ParseAsync(Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream);
        var text = await reader.ReadToEndAsync(cancellationToken);
        Parsed.Add((fileName, contentType, Encoding.UTF8.GetByteCount(text)));
        return new DocumentParseResult($"Parsed: {text}", "pdf", text.Length);
    }

    public bool IsSupported(string fileName) => true;
}
