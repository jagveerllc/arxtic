using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Slack;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>
/// Slack through the API (CONTRACTS C31.4, C38.3): its catalog entry, and <c>POST /api/hooks/slack</c> on the anonymous
/// hooks group: the URL check's answer, a 404 of every refusal, the body cap, and a message event that asks for
/// a check, with nothing about a source, a token or a body in any answer or log.
/// </summary>
public class SlackApiTests
{
    private const string Secret = "stub-slack-signing-secret";
    private const string Team = "T0STUB0001";
    private const string Channel = "C0STUB0001";

    private readonly InMemorySourceHookStore _hooks = new();
    private readonly FakeOutsideAccounts _accounts = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly CapturedLogs _logs = new();

    private ArxticApiFactory Factory(bool hooksOn = true, string? signingSecret = Secret) =>
        new(
            new Dictionary<string, string?>
            {
                ["Sources:Hooks:Enabled"] = hooksOn ? "true" : "false",
                ["Sources:Slack:SigningSecret"] = signingSecret ?? "",
                ["Sources:Hooks:MaxBodyBytes"] = "65536"
            },
            services =>
            {
                services.AddSingleton<ISourceHookStore>(_hooks);
                services.AddFakeAccounts(_accounts);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(new InMemorySourceSnapshotRepository());
                services.AddSingleton<IProjectRepository>(_projects);
                services.Replace(ServiceDescriptor.Singleton<ISourceCheckRequests>(_checks));
                services.AddSingleton<ILoggerProvider>(_logs);
            });

    private static HttpRequestMessage Signed(string body, string secret = Secret, DateTimeOffset? at = null)
    {
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/hooks/slack") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Slack-Request-Timestamp", timestamp);
        request.Headers.Add("X-Slack-Signature",
            "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}"))));
        return request;
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "slack", name));

    [Fact]
    public async Task TheRoute_IsMapped_Anonymous_OnTheHooksGroup()
    {
        await using var factory = Factory();
        factory.CreateClient();

        var route = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/hooks/slack");
        route.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Should().NotBeNull();
        route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");
    }

    [Fact]
    public async Task TheUrlCheck_GetsItsChallenge_OnlyWhenSigned()
    {
        await using var factory = Factory();
        var client = factory.CreateClient();

        var answered = await client.SendAsync(Signed(Fixture("event-url-verification.json")));
        var unsigned = await client.SendAsync(Signed(Fixture("event-url-verification.json"), secret: "wrong"));

        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        answered.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await answered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString()
            .Should().Be("3eZbrw1aBm2rZgRNFdxV2595E9CY3gmdALWMmHkvFXO7tYXAYM8P");
        await unsigned.AssertPlainAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EveryRefusal_IsTheSame404()
    {
        var body = Fixture("event-message.json");
        await using (var off = Factory(hooksOn: false))
            (await off.CreateClient().SendAsync(Signed(body))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using (var unsigned = Factory(signingSecret: null))
            (await unsigned.CreateClient().SendAsync(Signed(body))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var factory = Factory();
        var client = factory.CreateClient();
        foreach (var request in new[] { Signed(body, secret: "wrong"), Signed(body, at: DateTimeOffset.UtcNow.AddMinutes(-10)) })
        {
            await (await client.SendAsync(request)).AssertPlainAsync(HttpStatusCode.NotFound);
        }
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ABodyOverTheCap_Is413()
    {
        await using var factory = Factory();

        var response = await factory.CreateClient().SendAsync(Signed(new string('x', 70_000)));

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task AMessageEvent_AsksForACheck_OnceForAReplay_AndTheAnswerAndLogsSayNothing()
    {
        await using var factory = Factory();
        var workspace = factory.Workspaces.AddTeam("Acme", Guid.NewGuid());
        var project = new Project("Launch", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        var source = new Source(project.Id, ConnectorType.Slack, "Launch", JsonSerializer.Serialize(new { channel = Channel }));
        _sources.Sources.Add(source);
        _accounts.Add(project.Id, ConnectorType.Slack, Team, "Slack (Acme)");
        var client = factory.CreateClient();
        var body = Fixture("event-message.json");

        var first = await client.SendAsync(Signed(body));
        var replay = await client.SendAsync(Signed(body));

        first.StatusCode.Should().Be(HttpStatusCode.OK, "Slack asks for a 200 for each event received");
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        (await first.Content.ReadAsStringAsync()).Should().BeEmpty();
        _checks.Requests.Should().Equal((source.Id, TriggerType.Webhook, (Guid?)null));
        _logs.Messages.Should().Contain(m => m.StartsWith("Slack app hook (event_callback): 1 check requests"))
            .And.Contain(m => m.StartsWith("Slack app hook (event_callback): replayed"));
        _logs.Messages.Should().NotContain(m => m.Contains("Ship it.") || m.Contains(Secret) || m.Contains("v0="));
    }

    [Fact]
    public async Task TheCatalog_ListsSlack_WithItsAppHookWhenSignedAndOn()
    {
        await using var factory = Factory();

        var slack = (await factory.SignedIn("user|olivia", "Olivia").GetFromJsonAsync<JsonElement>("/api/connectors")).EnumerateArray()
            .Single(d => d.GetProperty("type").GetString() == "Slack");

        (slack.GetProperty("credentialProvider").GetString(), slack.GetProperty("group").GetString(), slack.GetProperty("appHook").GetBoolean())
            .Should().Be(("slack", "Chat", true));
        slack.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("Token");
    }

    [Fact]
    public async Task APastedToken_IsChecked_Stored_AndNeverShownOrLogged_EvenWhenACheckFails()
    {
        var slack = new FakeSlack();
        var snapshots = new InMemorySourceSnapshotRepository();
        await using var factory = new ArxticApiFactory(
            new Dictionary<string, string?> { ["App:SigningSecret"] = TestCredentials.Secret },
            services =>
            {
                services.AddSingleton<IAccessControlService>(new OwnerAccess());
                services.AddFakeAccounts(_accounts);
                services.AnswerOutbound(() => slack.Handler);
                services.AddSingleton<ISourceRepository>(_sources);
                services.AddSingleton<ISourceSnapshotRepository>(snapshots);
                services.AddSingleton<ISourceReadabilityListener>(new ReadabilityLog());
                services.AddSingleton<IProjectRepository>(_projects);
                services.AddSingleton<ILoggerProvider>(_logs);
            });
        var workspace = factory.Workspaces.AddTeam("Acme", Guid.NewGuid());
        var project = new Project("Launch", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        var client = factory.SignedIn("user|olivia", "Olivia");
        var path = $"/api/workspaces/acme/projects/{project.Id}/credentials/slack";

        var created = await client.PutAsJsonAsync(path, new { token = FakeSlack.Token });
        var user = await client.PutAsJsonAsync(path, new { token = "xoxp-a-user-token" });
        var wrong = await client.PutAsJsonAsync(path, new { token = "xoxb-wrong-token" });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("label").GetString(), body.GetProperty("account").GetString()).Should().Be(("Slack (Acme)", "acme-stub"));
        foreach (var refused in new[] { user, wrong })
        {
            refused.StatusCode.Should().Be((HttpStatusCode)422);
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("credential-rejected");
        }
        _accounts.Connected[_accounts.Accounts.Should().ContainSingle().Subject.Id].Key.Should().Be(FakeSlack.Token);

        // A check through the real checker, which Slack then refuses: the failure's message and every log say nothing of the token.
        var source = new Source(project.Id, ConnectorType.Slack, "Launch", JsonSerializer.Serialize(new { channel = Channel }));
        _sources.Sources.Add(source);
        slack.ValidTokens.Clear();
        SourceCheckResult result;
        using (var scope = factory.Services.CreateScope())
            result = await scope.ServiceProvider.GetRequiredService<ISourceChecker>().CheckAsync(source.Id, SourceCheckReason.Manual);

        result.Error.Should().Be("Slack (Acme) isn't connected any more. Connect it again.");
        var listed = await client.GetStringAsync($"/api/workspaces/acme/projects/{project.Id}/credentials");
        listed.Should().Contain("NeedsReconnect");
        foreach (var text in new[] { await created.Content.ReadAsStringAsync(), await user.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync(), listed })
            text.Should().NotContain(FakeSlack.Token).And.NotContain("xoxp-a-user-token").And.NotContain("xoxb-wrong-token");
        _logs.Messages.Should().NotContain(m => m.Contains(FakeSlack.Token) || m.Contains("xoxp-a-user-token") || m.Contains("xoxb-wrong-token"));
        _logs.Messages.Should().Contain(m => m.Contains("Slack (Acme) isn't connected"), "the failed check was logged, with its exception");
    }

    private sealed class OwnerAccess : IAccessControlService
    {
        private readonly Workspace _workspace = TestWorkspaces.Team();

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceMembership?>(new WorkspaceMembership(_workspace, WorkspaceRole.Owner));

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceMembership?>(new WorkspaceMembership(_workspace, WorkspaceRole.Owner));

        public Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProjectMembership?>(new ProjectMembership(FakeAccessControl.ProjectWith(projectId, "Launch", _workspace.Id, userId), _workspace, WorkspaceRole.Owner));
    }

    /// <summary>Every log message, formatted, with its exception.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturedLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}
