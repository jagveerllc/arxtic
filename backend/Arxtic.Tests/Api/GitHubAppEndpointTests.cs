using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>
/// Connecting a project through the GitHub App (CONTRACTS C33.5, C35.2): the install URL, and the setup, which
/// stores the installation only when this browser started it, the person may still edit the project and the installation is
/// one of their own, with the repositories the person can read. A forged <c>installation_id</c>
/// stores nothing; the App's user authorization refreshes the list.
/// </summary>
public sealed class GitHubAppEndpointTests
{
    private const string PublicUrl = "https://arxtic.example.org";
    private const string CookieName = "connect-github";

    private sealed class Harness
    {
        public RoleAccess Access { get; init; } = new(WorkspaceRole.Member);
        public FakeOutsideAccounts Accounts { get; } = new();
        public FakeInstallations Installations { get; } = new();
        public ManualTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
        public bool App { get; init; } = true;

        public ArxticApiFactory Factory()
        {
            var settings = new Dictionary<string, string?>
            {
                ["App:PublicUrl"] = PublicUrl,
                ["App:SigningSecret"] = TestCredentials.Secret
            };
            if (App)
            {
                var app = GitHubAppTests.App().App;
                settings["GitHub:App:AppId"] = app.AppId;
                settings["GitHub:App:Slug"] = app.Slug;
                settings["GitHub:App:ClientId"] = app.ClientId;
                settings["GitHub:App:ClientSecret"] = app.ClientSecret;
                settings["GitHub:App:PrivateKey"] = app.PrivateKey;
                settings["GitHub:App:WebhookSecret"] = app.WebhookSecret;
            }
            return new ArxticApiFactory(settings, services =>
            {
                services.AddSingleton<IAccessControlService>(Access);
                services.AddFakeAccounts(Accounts);
                services.Replace(ServiceDescriptor.Scoped<IGitHubInstallations>(_ => Installations));
                services.AddSingleton<TimeProvider>(Time);
            });
        }

        /// <summary>A browser: no automatic redirects, cookies sent by hand.</summary>
        public static HttpClient Browser(ArxticApiFactory factory) =>
            factory.SignedIn("user|olivia", "Olivia", new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        public static async Task<(Uri InstallUrl, string State, string Kept, string Cookie)> AuthorizeAsync(HttpClient client, Guid projectId)
        {
            var response = await client.GetAsync($"/api/connectors/github/authorize?projectId={projectId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var url = new Uri((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorizeUrl").GetString()!);
            var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;
            var cookie = response.Headers.GetValues("Set-Cookie").Single();
            return (url, state, cookie.Split(';')[0][(CookieName.Length + 1)..], cookie);
        }

        public static Task<HttpResponseMessage> SetupAsync(HttpClient client, string? state, string? kept, string query = "code=the-code&installation_id=42&setup_action=install")
        {
            var request = new HttpRequestMessage(HttpMethod.Get,
                $"/api/connectors/github/setup?{query}{(state is null ? "" : $"&state={Uri.EscapeDataString(state)}")}");
            if (kept is not null)
                request.Headers.Add("Cookie", $"{CookieName}={kept}");
            return client.SendAsync(request);
        }
    }

    public sealed class FakeInstallations : IGitHubInstallations
    {
        public List<(string Code, long InstallationId)> Calls { get; } = [];
        public IReadOnlyList<string> Repositories { get; set; } = ["octo-org/hello-world"];
        public Func<long, GitHubInstallation?> Answer { get; set; }

        public FakeInstallations() =>
            Answer = id => id == 42
                ? new GitHubInstallation(42, "octo-org", "Organization", "selected", "octocat", Repositories,
                    Repositories.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => 1296269L + x.i))
                : null;
        public bool Refuse { get; set; }

        public Task<GitHubInstallation?> FindUsersInstallationAsync(string code, long installationId, CancellationToken ct)
        {
            Calls.Add((code, installationId));
            return Refuse ? throw new GitHubCodeExchangeException("refused") : Task.FromResult(Answer(installationId));
        }
    }

    private static string Location(HttpResponseMessage response) => response.Headers.Location!.ToString();

    [Fact]
    public async Task Authorize_GivesTheAppsInstallPage_WithARandomState_AndAShortLivedCookie()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();

        var (url, state, _, cookie) = await Harness.AuthorizeAsync(Harness.Browser(factory), Guid.NewGuid());

        url.GetLeftPart(UriPartial.Path).Should().Be("https://github.com/apps/arxtic-test/installations/new");
        state.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        var lower = cookie.ToLowerInvariant();
        lower.Should().Contain("path=/api/connectors/github/setup").And.Contain("max-age=600").And.Contain("samesite=lax")
            .And.Contain("httponly").And.Contain("secure");
    }

    [Fact]
    public async Task Authorize_WithoutTheApp_OrForAViewer_IsRefused()
    {
        await using (var off = new Harness { App = false }.Factory())
        {
            var response = await Harness.Browser(off).GetAsync($"/api/connectors/github/authorize?projectId={Guid.NewGuid()}");
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("connector-not-configured");
        }

        await using (var viewer = new Harness { Access = new RoleAccess(WorkspaceRole.Viewer) }.Factory())
            (await Harness.Browser(viewer).GetAsync($"/api/connectors/github/authorize?projectId={Guid.NewGuid()}"))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using (var outsider = new Harness { Access = new RoleAccess(null) }.Factory())
            (await Harness.Browser(outsider).GetAsync($"/api/connectors/github/authorize?projectId={Guid.NewGuid()}"))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Setup_InTheBrowserThatStartedIt_StoresTheInstallation_AndDeletesTheCookie()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var projectId = Guid.NewGuid();
        var (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);

        var response = await Harness.SetupAsync(client, state, kept);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        Location(response).Should().Be($"{PublicUrl}/connected?connector=github&result=connected");
        harness.Installations.Calls.Should().Equal(("the-code", 42L));
        var account = harness.Accounts.Accounts.Should().ContainSingle().Subject;
        (account.OwnerId, account.Provider, account.ExternalId, account.Name).Should().Be((projectId, "github", "42", "GitHub (octo-org)"));
        var connected = harness.Accounts.Connected[account.Id];
        (connected.Tokens, connected.Key).Should().Be((null, null), "an App connection stores no token");
        using var metadata = JsonDocument.Parse(account.Details!);
        metadata.RootElement.GetProperty("accountLogin").GetString().Should().Be("octo-org");
        metadata.RootElement.GetProperty("accountType").GetString().Should().Be("Organization");
        metadata.RootElement.GetProperty("repositorySelection").GetString().Should().Be("selected");
        metadata.RootElement.GetProperty("repositories").EnumerateArray().Select(r => r.GetString()).Should().Equal("octo-org/hello-world");
        metadata.RootElement.GetProperty("listedBy").GetString().Should().Be("octocat");
        metadata.RootElement.GetProperty("repositoryIds").GetProperty("octo-org/hello-world").GetInt64().Should().Be(1296269);
        metadata.RootElement.GetProperty("listedAt").GetDateTimeOffset().Should().BeCloseTo(harness.Time.GetUtcNow(), TimeSpan.FromSeconds(1));

        var deleted = response.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        deleted.Should().StartWith($"{CookieName}=;").And.Contain("expires=thu, 01 jan 1970").And.Contain("path=/api/connectors/github/setup");
    }

    [Fact]
    public async Task Setup_AForgedInstallation_NotAmongThePersonsOwn_StoresNothing()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var projectId = Guid.NewGuid();
        var (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);

        var response = await Harness.SetupAsync(client, state, kept, "code=the-code&installation_id=99&setup_action=install");

        Location(response).Should().EndWith("/connected?connector=github&result=error&reason=forbidden");
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task ReconnectingAnActiveApp_GoesThroughTheAppsUserAuthorization_AndRefreshesTheRepositories()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var projectId = Guid.NewGuid();
        var (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);
        await Harness.SetupAsync(client, state, kept);

        // The person was given another repository: GitHub sends nobody back from an installed App's install page.
        harness.Installations.Repositories = ["octo-org/hello-world", "octo-org/handbook"];
        harness.Time.Advance(TimeSpan.FromHours(1));
        var (url, refreshState, refreshKept, _) = await Harness.AuthorizeAsync(client, projectId);
        url.GetLeftPart(UriPartial.Path).Should().Be("https://github.com/login/oauth/authorize");
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        (query["client_id"], query["state"], query["redirect_uri"]).Should().Be(("Iv1.test", refreshState, null),
            "the App's callback URL is the setup route");

        var response = await Harness.SetupAsync(client, refreshState, refreshKept, "code=the-second-code");

        Location(response).Should().EndWith("/connected?connector=github&result=connected");
        harness.Installations.Calls.Should().Equal(("the-code", 42L), ("the-second-code", 42L));
        var account = harness.Accounts.Accounts.Should().ContainSingle().Subject;
        using var metadata = JsonDocument.Parse(account.Details!);
        metadata.RootElement.GetProperty("repositories").EnumerateArray().Select(r => r.GetString())
            .Should().Equal("octo-org/hello-world", "octo-org/handbook");
        metadata.RootElement.GetProperty("listedAt").GetDateTimeOffset().Should().BeCloseTo(harness.Time.GetUtcNow(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ASetupWithoutAnInstallation_ForAProjectWithoutTheApp_OrARevokedConnection_IsRefusedOrInstallsAgain()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var projectId = Guid.NewGuid();

        var (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);
        Location(await Harness.SetupAsync(client, state, kept, "code=the-code")).Should().EndWith("reason=token_exchange_failed");
        harness.Installations.Calls.Should().BeEmpty();

        (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);
        await Harness.SetupAsync(client, state, kept);
        harness.Accounts.Accounts.Single().RefusedAt = harness.Time.GetUtcNow();
        var (url, _, _, _) = await Harness.AuthorizeAsync(client, projectId);
        url.GetLeftPart(UriPartial.Path).Should().Be("https://github.com/apps/arxtic-test/installations/new",
            "an App removed on GitHub is installed again");
    }

    [Fact]
    public async Task Setup_AnotherBrowsersCookie_ATamperedOrMissingState_OrAnExpiredOne_IsRefused()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var (_, attackerState, _, _) = await Harness.AuthorizeAsync(client, Guid.NewGuid());
        var (_, victimState, victimKept, _) = await Harness.AuthorizeAsync(client, Guid.NewGuid());

        Location(await Harness.SetupAsync(client, attackerState, victimKept)).Should().EndWith("reason=invalid_state");
        Location(await Harness.SetupAsync(client, attackerState, null)).Should().EndWith("reason=invalid_state");
        Location(await Harness.SetupAsync(client, victimState[..^2] + "AA", victimKept)).Should().EndWith("reason=invalid_state");
        Location(await Harness.SetupAsync(client, null, victimKept)).Should().EndWith("reason=invalid_state");
        harness.Time.Advance(TimeSpan.FromMinutes(11));
        Location(await Harness.SetupAsync(client, victimState, victimKept)).Should().EndWith("reason=invalid_state");

        harness.Installations.Calls.Should().BeEmpty("nothing reaches GitHub");
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task Setup_APendingApproval_ARefusedCode_OrMissingParameters_EndWithTheirReason()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var projectId = Guid.NewGuid();

        async Task<string> Run(string query)
        {
            var (_, state, kept, _) = await Harness.AuthorizeAsync(client, projectId);
            return Location(await Harness.SetupAsync(client, state, kept, query));
        }

        (await Run("installation_id=42&setup_action=request")).Should().EndWith("result=error&reason=pending_approval");
        (await Run("installation_id=42&setup_action=install")).Should().EndWith("result=error&reason=denied");
        (await Run("code=c&installation_id=x&setup_action=install")).Should().EndWith("result=error&reason=token_exchange_failed");
        harness.Installations.Refuse = true;
        (await Run("code=c&installation_id=42&setup_action=install")).Should().EndWith("result=error&reason=token_exchange_failed");
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task Setup_SomeoneWhoCantEditAnyMore_StoresNothing()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = Harness.Browser(factory);
        var (_, state, kept, _) = await Harness.AuthorizeAsync(client, Guid.NewGuid());
        harness.Access.Role = WorkspaceRole.Viewer;

        var response = await Harness.SetupAsync(client, state, kept);

        Location(response).Should().Be($"{PublicUrl}/connected?connector=github&result=error&reason=forbidden");
        harness.Installations.Calls.Should().BeEmpty();
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    /// <summary>Access by one role, which a test may change (null: not a member).</summary>
    public sealed class RoleAccess(WorkspaceRole? role) : IAccessControlService
    {
        public WorkspaceRole? Role { get; set; } = role;

        private FakeAccessControl Current => Role is { } r ? FakeAccessControl.Allow(r) : FakeAccessControl.Deny();

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default) =>
            Current.GetMembershipAsync(userId, slug, cancellationToken);
        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
            Current.GetMembershipAsync(userId, workspaceId, cancellationToken);
        public Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
            Current.GetProjectAccessAsync(userId, projectId, cancellationToken);
    }

    [Fact]
    public async Task TheOAuthAppRoutes_AreGone()
    {
        await using var factory = new Harness().Factory();
        var client = Harness.Browser(factory);

        (await client.GetAsync($"/api/github/authorize?projectId={Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/github/callback?code=x&state=y")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var config = await client.GetFromJsonAsync<JsonElement>("/api/config");
        config.GetProperty("settings").GetProperty("connectors").GetProperty("githubApp").GetBoolean().Should().BeTrue();
        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/connectors");
        var gitHub = catalog.EnumerateArray().Single(c => c.GetProperty("type").GetString() == "GitHub");
        gitHub.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("GitHubApp");
        gitHub.GetProperty("appHook").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task TheAppsWebhook_IsAnonymous_And404WhenUnsigned()
    {
        await using var factory = new Harness().Factory();

        var response = await factory.CreateClient().PostAsync("/api/hooks/github", new StringContent("{}"));

        await response.AssertPlainAsync(HttpStatusCode.NotFound);
    }
}
