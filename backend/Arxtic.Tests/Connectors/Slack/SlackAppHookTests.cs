using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>
/// The Slack app's Events hook (CONTRACTS C38.3) on the fixtures: Slack's signature and timestamp, the URL check, replays
/// and retries, and message events matched to the Slack sources of the projects connected to that team. It only ever
/// asks for source checks.
/// </summary>
public sealed class SlackAppHookTests
{
    private const string Secret = "slack-signing-secret";
    private const string Team = "T0STUB0001";
    private const string Channel = "C0STUB0001";
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    private readonly InMemorySourceHookStore _hooks = new();
    private readonly FakeOutsideAccounts _accounts = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly Workspace _workspace;
    private readonly Project _project;
    private readonly Source _launch;

    public SlackAppHookTests()
    {
        _workspace = _workspaces.AddTeam("Acme", Guid.NewGuid());
        _project = AddProject();
        _launch = SlackSource(_project, Channel);
        Connect(_project, Team);
    }

    private Project AddProject()
    {
        var project = new Project("Launch", _workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        return project;
    }

    private Source SlackSource(Project project, string channel)
    {
        var source = new Source(project.Id, ConnectorType.Slack, "Channel", JsonSerializer.Serialize(new { channel }));
        _sources.Sources.Add(source);
        return source;
    }

    private void Connect(Project project, string team, bool signedIn = false) =>
        _accounts.Add(project.Id, ConnectorType.Slack, team, "Slack (Acme)", signedIn: signedIn);

    private SlackAppHookReceiver Receiver(string? signingSecret = Secret, bool hooksEnabled = true, IHookRateLimits? limits = null) =>
        new(Options.Create(new SlackOptions { SigningSecret = signingSecret }), Options.Create(new SourceHooksOptions { Enabled = hooksEnabled }),
            _hooks, limits ?? new HookRateLimits(TimeProvider.System), _accounts, _sources, _snapshots,
            new HookWorkspaceGate(_projects, _workspaces, new ManualTimeProvider(Now)), _checks, new ManualTimeProvider(Now),
            NullLogger<SlackAppHookReceiver>.Instance);

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "slack", name));

    private static string Event(string channel = Channel, string team = Team, string eventId = "Ev0STUB0001", string type = "message")
    {
        var payload = JsonNode.Parse(Fixture("event-message.json"))!;
        payload["team_id"] = team;
        payload["event_id"] = eventId;
        payload["event"]!["channel"] = channel;
        payload["event"]!["type"] = type;
        return payload.ToJsonString();
    }

    private static HookRequest Signed(string body, string secret = Secret, DateTimeOffset? at = null, string? retry = null)
    {
        var timestamp = (at ?? Now).ToUnixTimeSeconds().ToString();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Slack-Request-Timestamp"] = timestamp,
            ["X-Slack-Signature"] = "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}")))
        };
        if (retry is not null)
            headers["X-Slack-Retry-Num"] = retry;
        return new HookRequest(headers, Encoding.UTF8.GetBytes(body), null, Now);
    }

    [Fact]
    public async Task AMessage_AsksForACheckOfEachSourceThatReadsTheChannel_InTheProjectsOfThatTeam()
    {
        var otherChannel = SlackSource(_project, "C0OTHER001");
        var page = new Source(_project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        _sources.Sources.Add(page);
        var second = AddProject();
        var alsoReads = SlackSource(second, Channel);
        Connect(second, Team);
        var otherTeam = AddProject();
        var notThisTeam = SlackSource(otherTeam, Channel);
        Connect(otherTeam, "T0ELSEWHERE");
        var notConnected = SlackSource(AddProject(), Channel);

        var answer = await Receiver().ReceiveAsync(Signed(Event()), default);

        answer.Should().Be(new SlackHookAnswer(HookAnswer.Accepted));
        _checks.Requests.Should().BeEquivalentTo([(_launch.Id, TriggerType.Webhook, (Guid?)null), (alsoReads.Id, TriggerType.Webhook, (Guid?)null)]);
        _ = (otherChannel, notThisTeam, notConnected);
    }

    [Fact]
    public async Task AnEventForAnotherTeamOrChannel_MarksNothing()
    {
        await Receiver().ReceiveAsync(Signed(Event(team: "T0ELSEWHERE")), default);
        await Receiver().ReceiveAsync(Signed(Event(channel: "C0OTHER001", eventId: "Ev2")), default);
        await Receiver().ReceiveAsync(Signed(Event(type: "reaction_added", eventId: "Ev3")), default);

        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ANamedChannel_MatchesTheIdItsLastCheckResolved()
    {
        var named = SlackSource(_project, "#launch");
        var unresolved = SlackSource(_project, "#other");
        await _snapshots.AddAsync(SourceSnapshot.Succeeded(named.Id, Now.UtcDateTime, "text", "hash", null, [], $"slack:{Channel}:1767304800.000600", null), default);

        await Receiver().ReceiveAsync(Signed(Event()), default);

        _checks.Requests.Select(r => r.SourceId).Should().BeEquivalentTo([_launch.Id, named.Id]);
        _ = unresolved;
    }

    [Fact]
    public async Task AWrongOrMissingSignature_AChangedBody_OrAStaleTimestamp_IsAnEmpty404()
    {
        var body = Event();

        (await Receiver().ReceiveAsync(Signed(body, secret: "wrong"), default)).Answer.Should().Be(HookAnswer.NotFound);
        var unsigned = Signed(body) with { Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
        (await Receiver().ReceiveAsync(unsigned, default)).Answer.Should().Be(HookAnswer.NotFound);
        var changed = Signed(body) with { Body = Encoding.UTF8.GetBytes(body.Replace(Channel, "C0OTHER001")) };
        (await Receiver().ReceiveAsync(changed, default)).Answer.Should().Be(HookAnswer.NotFound);
        (await Receiver().ReceiveAsync(Signed(body, at: Now.AddMinutes(-6)), default)).Answer.Should().Be(HookAnswer.NotFound);
        (await Receiver().ReceiveAsync(Signed(body, at: Now.AddMinutes(6)), default)).Answer.Should().Be(HookAnswer.NotFound);

        _checks.Requests.Should().BeEmpty();
        _hooks.Deliveries.Should().BeEmpty("nothing unverified is recorded");
    }

    [Fact]
    public async Task WithoutTheSigningSecret_OrWithHooksOff_TheRouteIsOff()
    {
        (await Receiver(signingSecret: null).ReceiveAsync(Signed(Event()), default)).Answer.Should().Be(HookAnswer.NotFound);
        (await Receiver(hooksEnabled: false).ReceiveAsync(Signed(Event()), default)).Answer.Should().Be(HookAnswer.NotFound);
        (await Receiver(signingSecret: null).ReceiveAsync(Signed(Fixture("event-url-verification.json")), default))
            .Should().Be(new SlackHookAnswer(HookAnswer.NotFound), "not even the URL check");
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheUrlCheck_IsAnswered_OnlyWhenSigned()
    {
        var body = Fixture("event-url-verification.json");

        (await Receiver().ReceiveAsync(Signed(body), default)).Challenge.Should().Be("3eZbrw1aBm2rZgRNFdxV2595E9CY3gmdALWMmHkvFXO7tYXAYM8P");
        (await Receiver().ReceiveAsync(Signed(body, secret: "wrong"), default)).Should().Be(new SlackHookAnswer(HookAnswer.NotFound));
        var odd = Signed("""{"type":"url_verification","challenge":"<script>"}""");
        (await Receiver().ReceiveAsync(odd, default)).Should().Be(new SlackHookAnswer(HookAnswer.Accepted), "a challenge that isn't one is never echoed");
    }

    [Fact]
    public async Task AReplayedEvent_OrSlacksRetryOfOne_AsksForNothing()
    {
        await Receiver().ReceiveAsync(Signed(Event()), default);
        (await Receiver().ReceiveAsync(Signed(Event()), default)).Answer.Should().Be(HookAnswer.Accepted);
        (await Receiver().ReceiveAsync(Signed(Event(), retry: "1"), default)).Answer.Should().Be(HookAnswer.Accepted);
        await Receiver().ReceiveAsync(Signed(Event(eventId: "Ev0STUB0002")), default);

        _checks.Requests.Should().HaveCount(2);
        _hooks.Deliveries.Select(d => d.Provider).Should().AllBe(SlackAppHookReceiver.DeliveryProvider);
    }

    [Fact]
    public async Task AnEventRefusedForTheLimit_IsReadWhenSlackRetriesIt()
    {
        var limits = new RefuseOnce();

        var refused = await Receiver(limits: limits).ReceiveAsync(Signed(Event()), default);
        var retried = await Receiver(limits: limits).ReceiveAsync(Signed(Event(), retry: "1"), default);

        refused.Answer.Kind.Should().Be(HookAnswerKind.TooManyRequests);
        retried.Answer.Should().Be(HookAnswer.Accepted);
        _checks.Requests.Select(r => r.SourceId).Should().Equal(_launch.Id);
    }

    [Fact]
    public async Task AnEventThatFailsOnOurSide_IsForgotten_SoSlacksRetryIsRead()
    {
        _checks.FailNext = new InvalidOperationException("The database is down.");

        var failed = await Receiver().ReceiveAsync(Signed(Event()), default);
        var retried = await Receiver().ReceiveAsync(Signed(Event(), retry: "1"), default);

        failed.Answer.Should().Be(HookAnswer.Failed);
        retried.Answer.Should().Be(HookAnswer.Accepted);
        _checks.Requests.Select(r => r.SourceId).Should().Equal(_launch.Id);
    }

    [Fact]
    public async Task AWorkspaceWithoutHooks_OrAnAccountToConnectAgain_IsSkipped()
    {
        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Without(EntitlementKeys.Features.SourceHooks));
        await Receiver().ReceiveAsync(Signed(Event()), default);
        _checks.Requests.Should().BeEmpty();

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Everything);
        _accounts.Accounts.Single().RefusedAt = Now;
        await Receiver().ReceiveAsync(Signed(Event(eventId: "Ev2")), default);
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SomethingThatIsntJson_IsAcceptedAndIgnored()
    {
        (await Receiver().ReceiveAsync(Signed("not json"), default)).Answer.Should().Be(HookAnswer.Accepted);
        _checks.Requests.Should().BeEmpty();
    }

    /// <summary>The first request is over the limit; the rest aren't.</summary>
    private sealed class RefuseOnce : IHookRateLimits
    {
        private bool _refused;

        public bool TryAcquire(string key, int permitsPerMinute, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.FromSeconds(30);
            if (_refused)
                return true;
            _refused = true;
            return false;
        }
    }
}
