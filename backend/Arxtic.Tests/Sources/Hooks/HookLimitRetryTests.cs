using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Entitlements;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// A delivery refused by the per-hook or the GitHub App's limit isn't recorded, and one that fails on this side (500)
/// is forgotten again, so the provider's retry with the same delivery ID is read, not swallowed as a replay (R6-a
/// finding 7; C34.4 steps 4 and 5, C35.4).
/// </summary>
public sealed class HookLimitRetryTests
{
    private const string Secret = "jira-hook-secret-0123456789";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemorySourceHookStore _hooks = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly FakeSourceCheckRequests _checks = new();
    private readonly SwitchableLimits _limits = new();
    private readonly HookWorkspaceGate _gate;

    public HookLimitRetryTests() => _gate = new HookWorkspaceGate(_projects, _workspaces, TimeProvider.System);

    private static string Sign(string body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    /// <summary>A Jira-mode hook on a source, its receiver, and a signed delivery to it.</summary>
    private async Task<(SourceHookReceiver Receiver, string HookId, HookRequest Delivery)> JiraHook()
    {
        var workspace = _workspaces.AddTeam("Acme", Guid.NewGuid());
        var project = new Project("Roadmap", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        var source = new Source(project.Id, ConnectorType.Jira, "Issues", """{"site":"https://acme.atlassian.net","jql":"project = ACME"}""");
        _sources.Sources.Add(source);
        var app = TestCredentials.App();
        var hook = new SourceHook(source.Id, HookSecrets.NewHookId(), HookMode.Jira, app.Seal(StoredSecrets.Hook, source.Id, Secret), true, null,
            Now.UtcDateTime);
        await _hooks.AddAsync(hook, default);
        var receiver = new SourceHookReceiver(_hooks, app, new HookVerifiers(), _sources, _gate, _checks, _limits,
            Options.Create(new SourceHooksOptions { Enabled = true }), new ManualTimeProvider(Now), NullLogger<SourceHookReceiver>.Instance);
        const string body = """{"webhookEvent":"jira:issue_updated"}""";
        var delivery = new HookRequest(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [JiraHookVerifier.SignatureHeader] = Sign(body, Secret),
            [JiraHookVerifier.DeliveryHeader] = "delivery-1"
        }, Encoding.UTF8.GetBytes(body), null, Now);
        return (receiver, hook.HookId, delivery);
    }

    [Fact]
    public async Task APerSourceDelivery_ThatFailsOnOurSide_IsForgotten_SoItsRetryIsRead()
    {
        var (receiver, hookId, delivery) = await JiraHook();
        _checks.FailNext = new InvalidOperationException("The database is down.");

        (await receiver.ReceiveAsync(hookId, delivery, default)).Should().Be(HookAnswer.Failed);
        _hooks.Deliveries.Should().BeEmpty("a delivery that failed here is forgotten");

        (await receiver.ReceiveAsync(hookId, delivery, default)).Should().Be(HookAnswer.Accepted);
        _checks.Requests.Should().ContainSingle();
        _hooks.Deliveries.Should().ContainSingle();
    }

    [Fact]
    public async Task APerSourceDelivery_RefusedByTheLimit_IsReadWhenItsSentAgain()
    {
        var (receiver, hookId, delivery) = await JiraHook();

        _limits.Refuse = true;
        (await receiver.ReceiveAsync(hookId, delivery, default)).Kind.Should().Be(HookAnswerKind.TooManyRequests);
        _hooks.Deliveries.Should().BeEmpty("a refused delivery isn't recorded");
        _checks.Requests.Should().BeEmpty();

        _limits.Refuse = false;
        (await receiver.ReceiveAsync(hookId, delivery, default)).Should().Be(HookAnswer.Accepted);
        _checks.Requests.Should().ContainSingle("the retry is read");

        (await receiver.ReceiveAsync(hookId, delivery, default)).Should().Be(HookAnswer.Accepted);
        _checks.Requests.Should().ContainSingle("a third time, it's a replay");
    }

    private GitHubAppHookReceiver AppReceiver(GitHubOptions options, FakeOutsideAccounts? accounts = null, FakeGitHubAppTokens? tokens = null) =>
        new(Options.Create(options), _hooks, _limits, accounts ?? new FakeOutsideAccounts(), _sources, _gate, _checks,
            tokens ?? new FakeGitHubAppTokens(), new ManualTimeProvider(Now), NullLogger<GitHubAppHookReceiver>.Instance);

    private static HookRequest AppDelivery(GitHubOptions options, string eventName, string body) =>
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GitHubHookVerifier.EventHeader] = eventName,
            [GitHubHookVerifier.DeliveryHeader] = "72d3162e-cc78-11e3-81ab-4c9367dc0958",
            [GitHubHookVerifier.SignatureHeader] = Sign(body, options.App.WebhookSecret)
        }, Encoding.UTF8.GetBytes(body), null, Now);

    [Fact]
    public async Task AGitHubAppInstallationEvent_WhoseConfirmationFails_IsForgotten_SoItsRedeliveryIsRead()
    {
        var options = GitHubAppTests.App();
        var accounts = new FakeOutsideAccounts();
        var account = accounts.Add(Guid.NewGuid(), ConnectorType.GitHub, "42", "GitHub (octo-org)");
        var tokens = new FakeGitHubAppTokens { State = _ => throw new HttpRequestException("GitHub is down.") };
        var receiver = AppReceiver(options, accounts, tokens);
        var delivery = AppDelivery(options, "installation", """{"action":"suspend","installation":{"id":42}}""");

        (await receiver.ReceiveAsync(delivery, default)).Should().Be(HookAnswer.Failed);
        _hooks.Deliveries.Should().BeEmpty("a delivery that failed here is forgotten");

        tokens.State = _ => GitHubInstallationState.Suspended;
        (await receiver.ReceiveAsync(delivery, default)).Should().Be(HookAnswer.Accepted);
        account.RefusedAt.Should().Be(Now);
        _hooks.Deliveries.Should().ContainSingle();
    }

    [Fact]
    public async Task AGitHubAppDelivery_RefusedByTheAppWideLimit_IsReadWhenItsSentAgain()
    {
        var options = GitHubAppTests.App();
        var receiver = AppReceiver(options);
        var delivery = AppDelivery(options, "ping", """{"zen":"Keep it logically awesome.","hook_id":1}""");

        _limits.Refuse = true;
        (await receiver.ReceiveAsync(delivery, default)).Kind.Should().Be(HookAnswerKind.TooManyRequests);
        _hooks.Deliveries.Should().BeEmpty();

        _limits.Refuse = false;
        (await receiver.ReceiveAsync(delivery, default)).Should().Be(HookAnswer.Accepted);
        _hooks.Deliveries.Should().ContainSingle().Which.Provider.Should().Be(GitHubAppHookReceiver.DeliveryProvider);
    }

    private sealed class SwitchableLimits : IHookRateLimits
    {
        public bool Refuse { get; set; }

        public bool TryAcquire(string key, int permitsPerMinute, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.FromSeconds(30);
            return !Refuse;
        }
    }
}
