using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Arxtic.Tests.Connectors.Jira;

/// <summary>
/// Jira and Linear through the real API (CONTRACTS C31.4, C33.4, C34, C39): their catalog entries, connecting a pasted
/// token (checked with the provider, the site against the outbound rules), and their signed hooks, with replays and
/// stale Linear deliveries asking for nothing.
/// </summary>
public sealed class JiraLinearApiTests : IAsyncLifetime
{
    private const string PublicUrl = "https://arxtic.example.org";
    private const string CloudSite = "https://your-team.atlassian.net";

    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemorySourceHookStore _hooks = new();
    private readonly FakeOutsideAccounts _accounts = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly User _member = new("user|max", "Max", "max@example.com");
    private readonly FakeHttpMessageHandler _provider;
    private ArxticApiFactory _factory = null!;
    private Workspace _acme = null!;
    private Project _roadmap = null!;
    private Source _jira = null!;
    private Source _linear = null!;

    public JiraLinearApiTests() =>
        _provider = IssueFixtures.Handler(request => request.RequestUri!.AbsolutePath switch
        {
            "/rest/api/3/myself" when request.Headers.Authorization?.Parameter ==
                Convert.ToBase64String(Encoding.UTF8.GetBytes("mia@example.org:api-token-1")) => IssueFixtures.Answer(IssueFixtures.Read("jira", "myself-cloud.json")),
            "/rest/api/3/myself" => IssueFixtures.Answer("""{"errorMessages":["Client must be authenticated"]}""", HttpStatusCode.Unauthorized),
            "/graphql" when request.Headers.TryGetValues("Authorization", out var key) && key.Single() == "lin_api_key1" =>
                IssueFixtures.Answer(IssueFixtures.Read("linear", "viewer.json")),
            "/graphql" => IssueFixtures.Answer(IssueFixtures.Read("linear", "error-authentication.json"), HttpStatusCode.BadRequest),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

    public Task InitializeAsync()
    {
        _factory = new ArxticApiFactory(
            new Dictionary<string, string?> { ["App:PublicUrl"] = PublicUrl, ["Sources:Hooks:Enabled"] = "true" },
            services =>
            {
                services.AddTransient<IStartupFilter, TestRemoteIpStartupFilter>();
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(new InMemorySourceSnapshotRepository());
                services.AddSingleton<IDocumentRepository>(_documents);
                var store = services.AddInMemoryLiveSections();
                store.Documents = _documents;
                store.Sources = _sources;
                store.Projects = _projects;
                services.AddSingleton<ISourceHookStore>(_hooks);
                services.AddFakeAccounts(_accounts);
                services.Replace(ServiceDescriptor.Singleton<ISourceCheckRequests>(_checks));
                services.AnswerOutbound(() => _provider);
            });
        _factory.Users.Users.Add(_member);
        _acme = _factory.Workspaces.AddTeam("Acme", _member.Id);
        _roadmap = new Project("Roadmap", _acme.Id, _member.Id);
        _projects.Projects.Add(_roadmap);
        _jira = new Source(_roadmap.Id, ConnectorType.Jira, "Sprint", """{"jql":"project = ENG ORDER BY updated DESC"}""");
        _linear = new Source(_roadmap.Id, ConnectorType.Linear, "Sprint (Linear)", """{"team":"ENG"}""");
        _sources.Sources.AddRange([_jira, _linear]);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private HttpClient Member() => OidcTestTokens.Client(_factory, OidcTestTokens.Token(_member.Sub, name: _member.Name));

    private string ProjectPath => $"/api/workspaces/{_acme.Slug}/projects/{_roadmap.Id}";

    private static async Task<(int, string?)> Problem(HttpResponseMessage response) =>
        ((int)response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());

    // ---- Catalog ----

    [Fact]
    public async Task TheCatalog_ListsJiraAndLinear_AsTheSourcesUiExpects()
    {
        var catalog = await Member().GetFromJsonAsync<JsonElement>("/api/connectors");

        var jira = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "Jira");
        var linear = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "Linear");
        foreach (var (entry, slug, mode) in new[] { (jira, "jira", "Jira"), (linear, "linear", "Linear") })
        {
            entry.GetProperty("group").GetString().Should().Be("Issues");
            entry.GetProperty("credentialProvider").GetString().Should().Be(slug);
            entry.GetProperty("credential").GetString().Should().Be("Required");
            entry.GetProperty("hookModes").EnumerateArray().Select(m => m.GetString()).Should().Equal(mode);
            entry.GetProperty("listsItems").GetBoolean().Should().BeTrue();
            entry.GetProperty("available").GetBoolean().Should().BeTrue();
        }
        jira.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("Token");
        linear.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("Token");
        jira.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString()).Should().Equal("jql", "maxItems", "fields");

        var config = await _factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");
        config.GetProperty("settings").GetProperty("connectors").GetProperty("available").EnumerateArray().Select(t => t.GetString())
            .Should().Contain(["Jira", "Linear"]);
    }

    // ---- Connecting a token ----

    [Fact]
    public async Task ConnectingJira_ChecksTheTokenAtTheSite_AndShowsTheSitesHost()
    {
        var response = await Member().PutAsJsonAsync($"{ProjectPath}/credentials/jira",
            new { token = "api-token-1", metadata = new { site = CloudSite + "/", flavor = "cloud", email = "mia@example.org" } });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var text = await response.Content.ReadAsStringAsync();
        text.Should().NotContain("api-token-1").And.NotContain("mia@example.org");
        var body = JsonDocument.Parse(text).RootElement;
        (body.GetProperty("provider").GetString(), body.GetProperty("kind").GetString(), body.GetProperty("label").GetString(),
            body.GetProperty("account").GetString()).Should().Be(("jira", "Token", "Jira (your-team.atlassian.net)", "your-team.atlassian.net"));
        var stored = _accounts.Accounts.Should().ContainSingle().Subject;
        stored.ExternalId.Should().Be(CloudSite);
        stored.Details.Should().Be("""{"site":"https://your-team.atlassian.net","flavor":"cloud","email":"mia@example.org"}""");
        _accounts.Connected[stored.Id].Key.Should().Be("api-token-1");
    }

    [Fact]
    public async Task ConnectingJira_ToAPrivateSite_Is400_AndNothingIsSent()
    {
        var response = await Member().PutAsJsonAsync($"{ProjectPath}/credentials/jira",
            new { token = "api-token-1", metadata = new { site = "https://192.168.1.20", flavor = "datacenter" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("metadata.site");
        _provider.Requests.Should().BeEmpty();
        _accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task AJiraTokenJiraRefuses_Is422()
    {
        var response = await Member().PutAsJsonAsync($"{ProjectPath}/credentials/jira",
            new { token = "wrong-token", metadata = new { site = CloudSite, flavor = "cloud", email = "mia@example.org" } });

        (await Problem(response)).Should().Be((422, "credential-rejected"));
        _accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectingLinear_ChecksTheApiKey_AndShowsTheOrganization()
    {
        var created = await Member().PutAsJsonAsync($"{ProjectPath}/credentials/linear", new { token = "lin_api_key1" });
        var refused = await Member().PutAsJsonAsync($"{ProjectPath}/credentials/linear", new { token = "lin_api_wrong" });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("label").GetString(), body.GetProperty("account").GetString()).Should().Be(("Linear (Acme)", "Acme"));
        (await Problem(refused)).Should().Be((422, "credential-rejected"));
        _accounts.Accounts.Should().ContainSingle().Which.ExternalId.Should().Be("dc844923-f9a4-40a3-825c-dea7747e57d6");
    }

    [Fact]
    public async Task LinearOAuth_IsNotOffered_WithoutItsClient() =>
        (await Problem(await Member().GetAsync($"/api/connectors/linear/authorize?projectId={_roadmap.Id}")))
            .Should().Be((503, "connector-not-configured"));

    // ---- Hooks ----

    private async Task<JsonElement> CreateHook(Source source, object body)
    {
        var response = await Member().PutAsJsonAsync($"{ProjectPath}/sources/{source.Id}/hook", body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpStatusCode> Post(JsonElement hook, string body, Dictionary<string, string> headers, string? pathToken = null)
    {
        var path = new Uri(hook.GetProperty("url").GetString()!).AbsolutePath + (pathToken is null ? "" : $"/{pathToken}");
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(TestRemoteIpStartupFilter.Header, "203.0.113.7");
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        var response = await _factory.CreateClient().SendAsync(request);
        await response.AssertPlainAsync(response.StatusCode);
        return response.StatusCode;
    }

    private static string Hex(string body, string secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    [Fact]
    public async Task JiraMode_ChecksXHubSignature_AndIgnoresAReplayedDelivery()
    {
        var hook = await CreateHook(_jira, new { mode = "Jira", enabled = true });
        (hook.GetProperty("instructions").GetString(), hook.GetProperty("urlWithToken").ValueKind).Should().Be(("jira", JsonValueKind.Null));
        var secret = hook.GetProperty("secret").GetString()!;
        var body = IssueFixtures.Read("jira", "webhook-issue-updated.json");
        Dictionary<string, string> Signed(string signature, string delivery = "d-1") =>
            new() { ["X-Hub-Signature"] = signature, ["X-Atlassian-Webhook-Identifier"] = delivery };

        (await Post(hook, body, Signed("sha256=" + Hex(body, secret)))).Should().Be(HttpStatusCode.OK);
        (await Post(hook, body, Signed("sha256=" + Hex(body, secret)))).Should().Be(HttpStatusCode.OK);
        _checks.Requests.Should().ContainSingle("the replayed delivery asks for nothing")
            .Which.Should().Be((_jira.Id, TriggerType.Webhook, (Guid?)null));

        (await Post(hook, body, Signed("sha256=" + Hex(body, "wrong"), "d-2"))).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, body.Replace("ENG-3", "ENG-4"), Signed("sha256=" + Hex(body, secret), "d-3"))).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, body, new() { ["X-Hub-Signature-256"] = "sha256=" + Hex(body, secret) })).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, body, new() { ["Authorization"] = $"Bearer {secret}" })).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, body, Signed("sha256=" + Hex(body, secret), "d-4"), pathToken: secret)).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, body, Signed("sha256=" + Hex(body, secret), "d-5"))).Should().Be(HttpStatusCode.OK, "a new delivery");
        _checks.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task LinearMode_UsesLinearsSecret_ARecentTimestamp_AndIgnoresAReplayedDelivery()
    {
        var hook = await CreateHook(_linear, new { mode = "Linear", enabled = true, providerSecret = "lin_wh_signing_secret" });
        (hook.GetProperty("instructions").GetString(), hook.GetProperty("secret").ValueKind).Should().Be(("linear", JsonValueKind.Null));
        string Body(DateTimeOffset sentAt) =>
            IssueFixtures.Read("linear", "webhook-issue-update.json").Replace("1767607200000", sentAt.ToUnixTimeMilliseconds().ToString());
        Dictionary<string, string> Signed(string body, string delivery, string secret = "lin_wh_signing_secret") =>
            new() { ["Linear-Signature"] = Hex(body, secret), ["Linear-Delivery"] = delivery, ["Linear-Event"] = "Issue" };

        var fresh = Body(DateTimeOffset.UtcNow.AddSeconds(-3));
        (await Post(hook, fresh, Signed(fresh, "234d1a4e-b617-4388-90fe-adc3633d6b72"))).Should().Be(HttpStatusCode.OK);
        (await Post(hook, fresh, Signed(fresh, "234d1a4e-b617-4388-90fe-adc3633d6b72"))).Should().Be(HttpStatusCode.OK);
        _checks.Requests.Should().ContainSingle("the replayed delivery asks for nothing").Which.SourceId.Should().Be(_linear.Id);

        var stale = Body(DateTimeOffset.UtcNow.AddMinutes(-5));
        (await Post(hook, stale, Signed(stale, "d-stale"))).Should().Be(HttpStatusCode.NotFound, "older than 60 s");
        (await Post(hook, fresh, Signed(fresh, "d-wrong", "another-secret"))).Should().Be(HttpStatusCode.NotFound);
        (await Post(hook, fresh, new() { ["X-Hub-Signature"] = "sha256=" + Hex(fresh, "lin_wh_signing_secret") })).Should().Be(HttpStatusCode.NotFound);
        _checks.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task AModeAnotherConnectorUses_Is422_AndLinearModeNeedsLinearsSecret()
    {
        var linearOnJira = await Member().PutAsJsonAsync($"{ProjectPath}/sources/{_jira.Id}/hook", new { mode = "Linear", providerSecret = "x" });
        var jiraOnLinear = await Member().PutAsJsonAsync($"{ProjectPath}/sources/{_linear.Id}/hook", new { mode = "Jira" });
        var noSecret = await Member().PutAsJsonAsync($"{ProjectPath}/sources/{_linear.Id}/hook", new { mode = "Linear" });
        var token = await Member().PutAsJsonAsync($"{ProjectPath}/sources/{_jira.Id}/hook", new { mode = "Token", enabled = true });

        (await Problem(linearOnJira)).Should().Be((422, "hook-mode-not-allowed"));
        (await Problem(jiraOnLinear)).Should().Be((422, "hook-mode-not-allowed"));
        noSecret.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        token.StatusCode.Should().Be(HttpStatusCode.Created, "Token mode works for every source that can change");
    }

    [Fact]
    public async Task AnUnknownHook_WithAJiraOrLinearSignature_IsTheSame404()
    {
        var unknown = JsonDocument.Parse($$"""{"url":"{{PublicUrl}}/api/hooks/s/{{HookSecrets.NewHookId()}}"}""").RootElement;
        const string body = """{"webhookTimestamp":1}""";

        (await Post(unknown, body, new() { ["X-Hub-Signature"] = "sha256=" + Hex(body, "x"), ["X-Atlassian-Webhook-Identifier"] = "d" }))
            .Should().Be(HttpStatusCode.NotFound);
        (await Post(unknown, body, new() { ["Linear-Signature"] = Hex(body, "x"), ["Linear-Delivery"] = "d" })).Should().Be(HttpStatusCode.NotFound);
        _hooks.Deliveries.Should().BeEmpty();
        _checks.Requests.Should().BeEmpty();
    }
}
