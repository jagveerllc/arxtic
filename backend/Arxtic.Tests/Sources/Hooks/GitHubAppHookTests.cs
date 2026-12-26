using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Entitlements;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// The GitHub App's webhook (CONTRACTS C35.4), on the stub's fixtures (test/connector-stub/fixtures/github): the App's
/// signature, replays, pushes and releases matched to the sources of the projects connected to that installation, and
/// installation events. It only ever asks for source checks.
/// </summary>
public sealed class GitHubAppHookTests
{
    private const string Secret = "app-webhook-secret";
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemorySourceHookStore _hooks = new();
    private readonly FakeOutsideAccounts _accounts = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly FakeGitHubAppTokens _github = new();
    private readonly Workspace _workspace;
    private readonly Project _project;
    private readonly Source _readme;

    public GitHubAppHookTests()
    {
        _workspace = _workspaces.AddTeam("Acme", Guid.NewGuid());
        _project = new Project("Roadmap", _workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(_project);
        _readme = GitHubSource(_project, """{"owner":"octo-org","repo":"hello-world"}""");
        Connect(_project, "42");
    }

    private Source GitHubSource(Project project, string settings)
    {
        var source = new Source(project.Id, ConnectorType.GitHub, "Repo", settings);
        _sources.Sources.Add(source);
        return source;
    }

    private void Connect(Project project, string installation) =>
        _accounts.Add(project.Id, ConnectorType.GitHub, installation, "GitHub (octo-org)");

    private GitHubAppHookReceiver Receiver(GitHubOptions? options = null) =>
        new(Options.Create(options ?? GitHubAppTests.App()), _hooks, new HookRateLimits(TimeProvider.System), _accounts, _sources,
            new HookWorkspaceGate(_projects, _workspaces, new ManualTimeProvider(Now)), _checks, _github, new Fakes.ManualTimeProvider(Now),
            NullLogger<GitHubAppHookReceiver>.Instance);

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "github", name));

    private static HookRequest Delivery(string eventName, string body, string secret = Secret, string delivery = "72d3162e-cc78-11e3-81ab-4c9367dc0958") =>
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-GitHub-Event"] = eventName,
                ["X-GitHub-Delivery"] = delivery,
                ["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)))
            },
            Encoding.UTF8.GetBytes(body), null, Now);

    [Fact]
    public async Task APush_AsksForACheckOfEachSourceThatReadsIt_InTheProjectsOfThatInstallation()
    {
        var releases = GitHubSource(_project, """{"owner":"octo-org","repo":"hello-world","mode":"releases"}""");
        var develop = GitHubSource(_project, """{"owner":"octo-org","repo":"hello-world","branch":"develop"}""");
        var elsewhere = GitHubSource(_project, """{"owner":"octo-org","repo":"other"}""");
        var page = new Source(_project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        _sources.Sources.Add(page);
        var otherProject = new Project("Other", _workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(otherProject);
        var notConnected = GitHubSource(otherProject, """{"owner":"octo-org","repo":"hello-world"}""");

        var answer = await Receiver().ReceiveAsync(Delivery("push", Fixture("push-event.json")), default);

        answer.Should().Be(HookAnswer.Accepted);
        _checks.Requests.Should().Equal((_readme.Id, TriggerType.Webhook, (Guid?)null));
        _ = (releases, develop, elsewhere, notConnected);
    }

    [Fact]
    public async Task AReleaseEvent_AsksForTheReleasesSources()
    {
        var releases = GitHubSource(_project, """{"owner":"octo-org","repo":"hello-world","mode":"releases"}""");

        await Receiver().ReceiveAsync(Delivery("release", Fixture("release-event.json")), default);

        _checks.Requests.Select(r => r.SourceId).Should().Equal(releases.Id);
    }

    [Fact]
    public async Task AWrongOrMissingSignature_OrNoApp_IsAnEmpty404()
    {
        var push = Fixture("push-event.json");

        (await Receiver().ReceiveAsync(Delivery("push", push, secret: "wrong"), default)).Should().Be(HookAnswer.NotFound);
        var unsigned = Delivery("push", push) with { Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-GitHub-Event"] = "push" } };
        (await Receiver().ReceiveAsync(unsigned, default)).Should().Be(HookAnswer.NotFound);
        (await Receiver(new GitHubOptions()).ReceiveAsync(Delivery("push", push), default)).Should().Be(HookAnswer.NotFound);
        var changed = Delivery("push", push) with { Body = Encoding.UTF8.GetBytes(push.Replace("refs/heads/main", "refs/heads/evil")) };
        (await Receiver().ReceiveAsync(changed, default)).Should().Be(HookAnswer.NotFound);

        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AReplayedDelivery_AsksForNothing()
    {
        var push = Fixture("push-event.json");

        await Receiver().ReceiveAsync(Delivery("push", push), default);
        (await Receiver().ReceiveAsync(Delivery("push", push), default)).Should().Be(HookAnswer.Accepted);
        await Receiver().ReceiveAsync(Delivery("push", push, delivery: "another-delivery"), default);

        _checks.Requests.Should().HaveCount(2);
        _hooks.Deliveries.Select(d => d.Provider).Should().AllBe(GitHubAppHookReceiver.DeliveryProvider);
    }

    [Fact]
    public async Task APing_OrAnotherEvent_IsAccepted_AndAsksForNothing()
    {
        (await Receiver().ReceiveAsync(Delivery("ping", Fixture("ping-event.json")), default)).Should().Be(HookAnswer.Accepted);
        (await Receiver().ReceiveAsync(Delivery("issues", """{"action":"opened","installation":{"id":42}}""", delivery: "d-2"), default))
            .Should().Be(HookAnswer.Accepted);

        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AWorkspaceWithoutHooks_OrADeletedOne_IsSkipped()
    {
        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Without(EntitlementKeys.Features.SourceHooks));
        await Receiver().ReceiveAsync(Delivery("push", Fixture("push-event.json")), default);
        _checks.Requests.Should().BeEmpty();

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Everything);
        _workspace.MarkDeleted(DateTime.UtcNow);
        await Receiver().ReceiveAsync(Delivery("push", Fixture("push-event.json"), delivery: "d-2"), default);
        _checks.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task UninstallingOrSuspending_StopsTheConnections_AndUnsuspendingRestoresThem()
    {
        var removed = JsonNode.Parse(Fixture("installation-event.json"))!;

        _github.State = _ => GitHubInstallationState.Suspended;
        removed["action"] = "suspend";
        await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "d-1"), default);
        _accounts.Accounts.Single().RefusedAt.Should().Be(Now);
        await Receiver().ReceiveAsync(Delivery("push", Fixture("push-event.json"), delivery: "d-2"), default);
        _checks.Requests.Should().BeEmpty("a revoked installation's sources aren't asked for");

        _github.State = _ => GitHubInstallationState.Active;
        removed["action"] = "unsuspend";
        await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "d-3"), default);
        _accounts.Accounts.Single().RefusedAt.Should().BeNull();

        _github.State = _ => GitHubInstallationState.Gone;
        removed["action"] = "deleted";
        await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "d-4"), default);
        _accounts.Accounts.Single().RefusedAt.Should().Be(Now);
    }

    [Fact]
    public async Task AReplayedInstallationEvent_ThatGitHubsApiDoesntConfirm_ChangesNothing()
    {
        // A captured, correctly signed `deleted` delivery, replayed with a new X-GitHub-Delivery (which isn't signed).
        var removed = JsonNode.Parse(Fixture("installation-event.json"))!;
        removed["action"] = "deleted";

        var answer = await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "replay-1"), default);

        answer.Should().Be(HookAnswer.Accepted);
        _github.StateCalls.Should().Equal(42L);
        _accounts.Accounts.Single().RefusedAt.Should().BeNull("GitHub says the installation is active");

        // And the other way: a replayed `unsuspend` while the installation is still suspended.
        _github.State = _ => GitHubInstallationState.Suspended;
        removed["action"] = "suspend";
        await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "real-1"), default);
        removed["action"] = "unsuspend";
        await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "replay-2"), default);
        _accounts.Accounts.Single().RefusedAt.Should().Be(Now, "GitHub says it is still suspended");
    }

    [Fact]
    public async Task AnInstallationEvent_WhoseStateCantBeRead_ChangesNothing_AndOneNobodyHoldsAsksNothing()
    {
        _github.State = _ => throw new HttpRequestException("GitHub is down");
        var removed = JsonNode.Parse(Fixture("installation-event.json"))!;

        (await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "d-1"), default))
            .Should().Be(HookAnswer.Failed);
        _accounts.Accounts.Single().RefusedAt.Should().BeNull();

        removed["installation"]!["id"] = 7;
        (await Receiver().ReceiveAsync(Delivery("installation", removed.ToJsonString(), delivery: "d-2"), default))
            .Should().Be(HookAnswer.Accepted);
        _github.StateCalls.Should().Equal(42L);
    }
}
