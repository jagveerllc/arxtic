using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Notion;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>
/// Notion's API in memory, for the connector's tests, from <c>test/connector-stub/fixtures/notion/</c> (the stub's
/// <c>notion</c> provider serves the same state, and its tests check the shapes). Every request is recorded with its
/// body; <see cref="Fail"/> injects an answer for a path.
/// </summary>
public sealed class FakeNotion
{
    public const string Api = "https://api.notion.com";
    public const string Token = "ntn_project-token";
    public const string PageId = "59833787-2cf9-4fdf-8782-e53db20768a5";
    public const string DatabaseId = "a1d8501e-1ac1-43e9-a6bd-ea9fe6c8822b";
    public const string DataSourceId = "c174b72c-d782-432f-8dc0-b647e1c96df6";

    public JsonObject Me { get; } = Fixture("users-me.json").AsObject();
    public Dictionary<string, JsonObject> Pages { get; } = new();
    public Dictionary<string, List<JsonObject>> Blocks { get; } = new();
    public Dictionary<string, JsonObject> Databases { get; } = new();
    public Dictionary<string, JsonObject> DataSources { get; } = new();
    public Dictionary<string, List<JsonObject>> Rows { get; } = new();

    /// <summary>Every request, and its body.</summary>
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    public List<string> Paths => Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();

    /// <summary>The bearer tokens the API accepts.</summary>
    public HashSet<string> ValidTokens { get; } = [Token];

    private readonly List<(string PathContains, Func<HttpResponseMessage> Answer, int Times)> _failures = [];

    public FakeNotion()
    {
        var page = Fixture("page.json").AsObject();
        Pages[PageId] = page;
        Blocks[PageId] = Fixture("block-children.json")["results"]!.AsArray().Select(b => b!.AsObject()).ToList();
        foreach (var (id, list) in Fixture("block-children-nested.json").AsObject())
            Blocks[id] = list!["results"]!.AsArray().Select(b => b!.AsObject()).ToList();
        Databases[DatabaseId] = Fixture("database.json").AsObject();
        DataSources[DataSourceId] = Fixture("data-source.json").AsObject();
        Rows[DataSourceId] = Fixture("data-source-query.json")["results"]!.AsArray().Select(r => r!.AsObject()).ToList();
    }

    public static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "notion", name)))!;

    /// <summary>The next <paramref name="times"/> requests whose path and query contain <paramref name="pathContains"/> get <paramref name="answer"/>.</summary>
    public FakeNotion Fail(string pathContains, Func<HttpResponseMessage> answer, int times = 1)
    {
        _failures.Add((pathContains, answer, times));
        return this;
    }

    public FakeNotion Fail(string pathContains, HttpStatusCode status, string fixture, int times = 1, TimeSpan? retryAfter = null) =>
        Fail(pathContains, () =>
        {
            var answer = Json(status, Fixture(fixture).ToJsonString());
            if (retryAfter is { } wait)
                answer.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
            return answer;
        }, times);

    public HttpMessageHandler Handler => new Recorder(this);

    public RecordingPacer Pacer { get; } = new();

    /// <summary>The connector's clock; each request moves it on by <see cref="PerRequest"/>.</summary>
    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));

    public TimeSpan PerRequest { get; set; }

    public NotionApi ApiWith(NotionOptions? options = null) =>
        new(TestOutbound.On(() => Handler), Pacer, Options.Create(options ?? new NotionOptions()));

    /// <summary>A connector reading through this fake with <paramref name="credentials"/>.</summary>
    public NotionConnector Connector(FakeCredentialAccess credentials, NotionOptions? options = null) =>
        new(ApiWith(options), credentials,
            Time, NullLogger<NotionConnector>.Instance);

    public static FakeCredentialAccess Credentials(Guid projectId, string token = Token, CredentialKind kind = CredentialKind.Token) =>
        new FakeCredentialAccess().With(projectId, ConnectorType.Notion, token, kind, accountId: "e1e5a2c4-9f6b-4d3a-8a51-3c7f0b2d9e10");

    /// <summary>Adds a block under <paramref name="parent"/>, shaped like the fixtures' blocks.</summary>
    public JsonObject AddBlock(string parent, string type, JsonObject body, bool hasChildren = false)
    {
        var id = Guid.NewGuid().ToString();
        var block = new JsonObject
        {
            ["object"] = "block", ["id"] = id, ["parent"] = new JsonObject { ["type"] = "block_id", ["block_id"] = parent },
            ["created_time"] = "2025-11-02T09:00:00.000Z", ["last_edited_time"] = "2025-11-20T14:31:00.000Z",
            ["has_children"] = hasChildren, ["in_trash"] = false, ["type"] = type, [type] = body
        };
        if (!Blocks.TryGetValue(parent, out var children))
            Blocks[parent] = children = [];
        children.Add(block);
        return block;
    }

    public static JsonArray Text(string text) =>
    [
        new JsonObject
        {
            ["type"] = "text", ["text"] = new JsonObject { ["content"] = text, ["link"] = null },
            ["annotations"] = new JsonObject
            {
                ["bold"] = false, ["italic"] = false, ["strikethrough"] = false, ["underline"] = false, ["code"] = false, ["color"] = "default"
            },
            ["plain_text"] = text, ["href"] = null
        }
    ];

    private sealed class Recorder(FakeNotion notion) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            notion.Requests.Add(request);
            notion.Time.Advance(notion.PerRequest);
            notion.Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return notion.Answer(request, notion.Bodies[^1]);
        }
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string body)
    {
        var uri = request.RequestUri!;
        for (var i = 0; i < _failures.Count; i++)
        {
            var (contains, answer, times) = _failures[i];
            if (!uri.PathAndQuery.Contains(contains, StringComparison.Ordinal))
                continue;
            _failures[i] = (contains, answer, times - 1);
            if (times - 1 <= 0)
                _failures.RemoveAt(i);
            return answer();
        }

        if (!request.Headers.TryGetValues("Notion-Version", out var version) || version.Single() != NotionOptions.DefaultVersion)
            return Error(HttpStatusCode.BadRequest, "missing_version");
        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || !ValidTokens.Contains(auth.Parameter ?? ""))
            return Json(HttpStatusCode.Unauthorized, Fixture("error-401.json").ToJsonString());

        var path = uri.AbsolutePath;
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (path == "/v1/users/me")
            return Json(HttpStatusCode.OK, Me.ToJsonString());
        if (Regex.Match(path, "^/v1/pages/([^/]+)$") is { Success: true } page)
            return Pages.TryGetValue(page.Groups[1].Value, out var found) ? Json(HttpStatusCode.OK, found.ToJsonString()) : NotFound();
        if (Regex.Match(path, "^/v1/blocks/([^/]+)/children$") is { Success: true } blocks)
        {
            if (!Blocks.TryGetValue(blocks.Groups[1].Value, out var children))
                return NotFound();
            var size = int.Parse(query["page_size"] ?? "100");
            var start = query["start_cursor"] is { } cursor ? children.FindIndex(b => (string)b["id"]! == cursor) : 0;
            var results = children.Skip(start).Take(size).ToList();
            var next = start + size < children.Count ? (string)children[start + size]["id"]! : null;
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["object"] = "list", ["results"] = new JsonArray(results.Select(r => (JsonNode)r.DeepClone()).ToArray()),
                ["next_cursor"] = next, ["has_more"] = next is not null, ["type"] = "block", ["block"] = new JsonObject()
            }.ToJsonString());
        }
        if (Regex.Match(path, "^/v1/databases/([^/]+)$") is { Success: true } database)
            return Databases.TryGetValue(database.Groups[1].Value, out var found) ? Json(HttpStatusCode.OK, found.ToJsonString()) : NotFound();
        if (Regex.Match(path, "^/v1/data_sources/([^/]+)(/query)?$") is { Success: true } source)
        {
            if (!DataSources.TryGetValue(source.Groups[1].Value, out var dataSource))
                return NotFound();
            if (!source.Groups[2].Success)
                return Json(HttpStatusCode.OK, dataSource.ToJsonString());
            var named = query.GetValues("filter_properties") ?? [];
            var asked = JsonNode.Parse(body)!.AsObject();
            var rows = Rows.GetValueOrDefault(source.Groups[1].Value) ?? [];
            var size = (int?)asked["page_size"] ?? 100;
            var results = rows.Take(size).Select(r =>
            {
                var copy = r.DeepClone().AsObject();
                var properties = copy["properties"]!.AsObject();
                foreach (var name in properties.Select(p => p.Key).ToList())
                    if (name != "Name" && !named.Contains(name))
                        properties.Remove(name);
                return (JsonNode)copy;
            }).ToArray();
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["object"] = "list", ["results"] = new JsonArray(results), ["next_cursor"] = null, ["has_more"] = false,
                ["type"] = "page_or_data_source", ["page_or_data_source"] = new JsonObject()
            }.ToJsonString());
        }
        return NotFound();
    }

    private static HttpResponseMessage NotFound() => Json(HttpStatusCode.NotFound, Fixture("error-404.json").ToJsonString());

    private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        Json(status, new JsonObject { ["object"] = "error", ["status"] = (int)status, ["code"] = code, ["message"] = "Refused." }.ToJsonString());

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Records each wait's key, and never waits.</summary>
    public sealed class RecordingPacer : INotionPacer
    {
        public List<string> Keys { get; } = [];

        public Task WaitAsync(string key, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            return Task.CompletedTask;
        }
    }
}
