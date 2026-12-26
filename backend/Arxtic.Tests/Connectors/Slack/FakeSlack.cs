using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Infrastructure.Connectors.Slack;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>
/// Slack's Web API in memory, for the connector's tests, from <c>test/connector-stub/fixtures/slack/</c> (the stub's
/// <c>slack</c> provider serves the same state, and its tests check the shapes). Refusals are 200 <c>{ok: false}</c>, as
/// Slack's. Every request is recorded; <see cref="Fail"/> injects an answer for a method.
/// </summary>
public sealed class FakeSlack
{
    public const string Api = "https://slack.com/api";
    public const string Token = "xoxb-project-bot-token";
    public const string Team = "T0STUB0001";
    public const string Channel = "C0STUB0001";

    /// <summary>The day after the fixtures' messages (2026-01-01), so a 7-day window holds them all.</summary>
    public static readonly DateTimeOffset Now = new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    public JsonObject Auth { get; } = Fixture("auth-test.json").AsObject();
    public List<JsonObject> Channels { get; } = Fixture("conversations-list.json")["channels"]!.AsArray().Select(c => c!.AsObject()).ToList();
    public List<JsonObject> History { get; } = Fixture("conversations-history.json")["messages"]!.AsArray().Select(m => m!.AsObject()).ToList();
    public List<JsonObject> Replies { get; } = Fixture("conversations-replies.json")["messages"]!.AsArray().Select(m => m!.AsObject()).ToList();
    public Dictionary<string, JsonObject> Users { get; } = new()
    {
        ["U0ADA00001"] = Fixture("users-info.json")["user"]!.AsObject(),
        ["U0LIN00002"] = Fixture("users-info-no-display-name.json")["user"]!.AsObject()
    };

    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    /// <summary>The Web API methods called, in order (<c>conversations.history</c>).</summary>
    public List<string> Methods => Requests.Select(r => r.RequestUri!.AbsolutePath["/api/".Length..]).ToList();

    public HashSet<string> ValidTokens { get; } = [Token];

    public ManualTimeProvider Time { get; } = new(Now);

    private readonly List<(string Method, Func<HttpResponseMessage> Answer, int Times)> _failures = [];

    public static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "slack", name)))!;

    public FakeSlack Fail(string method, Func<HttpResponseMessage> answer, int times = 1)
    {
        _failures.Add((method, answer, times));
        return this;
    }

    public FakeSlack Fail(string method, string fixture, int times = 1) => Fail(method, () => Json(Fixture(fixture).ToJsonString()), times);

    public HttpMessageHandler Handler => new Recorder(this);

    public SlackApi ApiWith(SlackOptions? options = null) =>
        new(TestOutbound.On(() => Handler), Options.Create(options ?? new SlackOptions()));

    public SlackConnector Connector(FakeCredentialAccess credentials, SlackOptions? options = null,
        bool hooksEnabled = false, SlackDirectory? directory = null) =>
        new(ApiWith(options), directory ?? new SlackDirectory(Time), credentials,
            Options.Create(new SourceHooksOptions { Enabled = hooksEnabled }), Time, NullLogger<SlackConnector>.Instance);

    public static FakeCredentialAccess Credentials(Guid projectId, string token = Token, CredentialKind kind = CredentialKind.Token) =>
        new FakeCredentialAccess().With(projectId, ConnectorType.Slack, token, kind, accountId: Team,
            metadata: """{"teamDomain":"acme-stub","botUserId":"U0BOT00001"}""");

    private sealed class Recorder(FakeSlack slack) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            slack.Requests.Add(request);
            slack.Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return slack.Answer(request);
        }
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var method = request.RequestUri!.AbsolutePath["/api/".Length..];
        for (var i = 0; i < _failures.Count; i++)
        {
            var (failing, answer, times) = _failures[i];
            if (failing != method)
                continue;
            _failures[i] = (failing, answer, times - 1);
            if (times - 1 <= 0)
                _failures.RemoveAt(i);
            return answer();
        }
        if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || !ValidTokens.Contains(auth.Parameter ?? ""))
            return Json(Fixture("error-invalid-auth.json").ToJsonString());

        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        switch (method)
        {
            case "auth.test":
                return Json(Auth.ToJsonString());
            case "auth.revoke":
                ValidTokens.Remove(auth.Parameter!);
                return Json(Fixture("auth-revoke.json").ToJsonString());
            case "conversations.list":
                return Json(new JsonObject
                {
                    ["ok"] = true, ["channels"] = new JsonArray(Channels.Select(c => (JsonNode)c.DeepClone()).ToArray()),
                    ["response_metadata"] = new JsonObject { ["next_cursor"] = "" }
                }.ToJsonString());
            case "users.info":
                return Users.TryGetValue(query["user"] ?? "", out var user)
                    ? Json(new JsonObject { ["ok"] = true, ["user"] = user.DeepClone() }.ToJsonString())
                    : Json("""{"ok":false,"error":"user_not_found"}""");
            case "conversations.history":
            case "conversations.replies":
                var channel = Channels.FirstOrDefault(c => (string?)c["id"] == query["channel"]);
                if (channel is null)
                    return Json(Fixture("error-channel-not-found.json").ToJsonString());
                if (channel["is_member"]?.GetValue<bool>() == false)
                    return Json(Fixture("error-not-in-channel.json").ToJsonString());
                var oldest = decimal.Parse(query["oldest"] ?? "0", CultureInfo.InvariantCulture);
                var limit = int.Parse(query["limit"] ?? "100", CultureInfo.InvariantCulture);
                var start = query["cursor"] is { Length: > 0 } cursor ? int.Parse(cursor, CultureInfo.InvariantCulture) : 0;
                var all = (method == "conversations.history"
                        ? History
                        : Replies.Where(m => (string?)m["thread_ts"] == query["ts"] || (string?)m["ts"] == query["ts"]).ToList())
                    .Where(m => decimal.Parse((string)m["ts"]!, CultureInfo.InvariantCulture) > oldest)
                    .ToList();
                var page = all.Skip(start).Take(limit).Select(m => (JsonNode)m.DeepClone()).ToArray();
                var next = start + limit < all.Count ? (start + limit).ToString(CultureInfo.InvariantCulture) : "";
                return Json(new JsonObject
                {
                    ["ok"] = true, ["messages"] = new JsonArray(page), ["has_more"] = next.Length > 0,
                    ["response_metadata"] = new JsonObject { ["next_cursor"] = next }
                }.ToJsonString());
            default:
                return Json("""{"ok":false,"error":"unknown_method"}""");
        }
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage RateLimited(int seconds)
    {
        var answer = Json("""{"ok":false,"error":"ratelimited"}""", HttpStatusCode.TooManyRequests);
        answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return answer;
    }

    /// <summary>A message shaped like the fixtures', <paramref name="minutesAgo"/> before <see cref="Now"/>.</summary>
    public static JsonObject Message(string text, double minutesAgo, string user = "U0ADA00001", string? subtype = null)
    {
        var ts = (Now - TimeSpan.FromMinutes(minutesAgo)).ToUnixTimeMilliseconds() / 1000m;
        var message = new JsonObject { ["type"] = "message", ["user"] = user, ["text"] = text, ["ts"] = ts.ToString("0.000000", CultureInfo.InvariantCulture) };
        if (subtype is not null)
            message["subtype"] = subtype;
        return message;
    }
}
