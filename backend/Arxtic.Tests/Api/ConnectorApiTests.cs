using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Arxtic.Application.Authorization;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>
/// The catalog, the way to a service's sign-in page and back, and the account routes (CONTRACTS C31.4, C33.4, C33.5), on the
/// real API in memory with a fake service.
/// </summary>
public class ConnectorApiTests
{
    private const string PublicUrl = "https://arxtic.example.com";
    private const string Cookie = "connect-google";

    [Fact]
    public async Task Catalog_DescribesEveryBuiltInConnector()
    {
        await using var factory = new Harness().Factory();

        var catalog = await factory.SignedIn("user|olivia", "Olivia").GetFromJsonAsync<JsonElement>("/api/connectors");

        catalog.EnumerateArray().Select(d => d.GetProperty("type").GetString()).Should().Equal(
            "StaticDoc", "GitHub", "Api", "Rss", "Manual", "WebPage", "GoogleDrive", "Notion", "Slack", "Jira", "Linear", "InboundEmail", "Confluence");
        var google = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "GoogleDrive");
        (google.GetProperty("available").GetBoolean(), google.GetProperty("credentialKinds").GetArrayLength())
            .Should().Be((false, 0), "listed, but not set up: no Google OAuth client here");
        catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "InboundEmail").GetProperty("available").GetBoolean()
            .Should().BeFalse("inbound email is off until a format is set");
        var github = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "GitHub");
        github.GetProperty("label").GetString().Should().Be("GitHub");
        github.GetProperty("group").GetString().Should().Be("Code");
        github.GetProperty("credentialProvider").GetString().Should().Be("github");
        github.GetProperty("credential").GetString().Should().Be("Optional");
        github.GetProperty("credentialKinds").GetArrayLength().Should().Be(0, "no GitHub App is set up, and a kind is listed only when it can connect");
        github.GetProperty("hookModes").EnumerateArray().Select(m => m.GetString()).Should().Equal("GitHub");
        github.GetProperty("listsItems").GetBoolean().Should().BeTrue();
        var fields = github.GetProperty("fields").EnumerateArray().ToList();
        fields.Select(f => f.GetProperty("key").GetString()).Should().Equal("owner", "repo", "mode", "branch", "path", "paths", "maxItems");
        fields.Should().NotContain(f => f.GetProperty("key").GetString() == "token", "secrets are never catalog fields");
        var paths = fields.Single(f => f.GetProperty("key").GetString() == "paths");
        (paths.GetProperty("kind").GetString(), paths.GetProperty("max").GetInt32(), paths.GetProperty("maxLength").GetInt32())
            .Should().Be(("StringList", 20, 500), "max caps the entries and maxLength each entry");
        fields.Single(f => f.GetProperty("key").GetString() == "path").GetProperty("showWhen").GetString().Should().Be("mode=file");
        var page = catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "WebPage");
        (page.GetProperty("label").GetString(), page.GetProperty("group").GetString(), page.GetProperty("available").GetBoolean())
            .Should().Be(("Web page", "Web", true));
        catalog.EnumerateArray().Single(d => d.GetProperty("type").GetString() == "Manual").GetProperty("defaultInterval").GetString()
            .Should().Be("Manual");
    }

    [Fact]
    public async Task Authorize_ReturnsTheServicesUrl_WithPkce_AndSetsACookieForTheWayBackOnly()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        var response = await client.GetAsync($"/api/connectors/google/authorize?projectId={harness.ProjectId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var url = new Uri((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorizeUrl").GetString()!);
        var query = HttpUtility.ParseQueryString(url.Query);
        query["redirect_uri"].Should().Be($"{PublicUrl}/api/connectors/google/callback");
        query["state"].Should().NotBeNullOrEmpty();
        query["code_challenge_method"].Should().Be("S256");
        SetCookie(response).ToLowerInvariant().Should().Contain("path=/api/connectors/google/callback;").And.Contain("max-age=600").And.Contain("samesite=lax")
            .And.Contain("httponly").And.Contain("secure");
    }

    [Fact]
    public async Task Callback_InTheBrowserThatStartedIt_StoresTheAccount_AndGoesToThePageThatSaysSo()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        var flow = await harness.AuthorizeAsync(client);

        var response = await harness.CallbackAsync(client, $"code=the-code&picked_file_ids=file-one&state={Uri.EscapeDataString(flow.State)}", flow.Cookie);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().Be(new Uri($"{PublicUrl}/connected?connector=google&result=connected"));
        var exchange = harness.Provider.Exchanges.Should().ContainSingle().Subject;
        (exchange.Code, exchange.Callback).Should().Be(("the-code", $"{PublicUrl}/api/connectors/google/callback"));
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Verifier))).Should().Be(flow.Challenge);
        var account = harness.Accounts.Accounts.Should().ContainSingle().Subject;
        (account.OwnerId, account.Provider, account.ExternalId, account.Name).Should().Be((harness.ProjectId, "google", "account-1", "Test account"));
        harness.Accounts.Connected[account.Id].Tokens.Should().Be(harness.Provider.Tokens);
        var deleted = SetCookie(response).ToLowerInvariant();
        deleted.Should().StartWith($"{Cookie}=;").And.Contain("path=/api/connectors/google/callback").And.Contain("expires=thu, 01 jan 1970");
        deleted.Should().NotContain("max-age", "a Max-Age would keep the cookie alive whatever Expires says");

        var again = await harness.CallbackAsync(client, $"code=the-code&state={Uri.EscapeDataString(flow.State)}", cookieValue: null);
        Reason(again).Should().Be("invalid_state", "the flow is single use");
    }

    [Fact]
    public async Task PickedFiles_StayWithTheProject_AndEachPersonsAccountStaysToo()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        async Task<string?> PickAsync(string account, string files)
        {
            harness.Provider.Account = new OutsideProfile(account, $"Google ({account})");
            var flow = await harness.AuthorizeAsync(client);
            return Reason(await harness.CallbackAsync(client, $"code=c&picked_file_ids={files}&state={Uri.EscapeDataString(flow.State)}", flow.Cookie));
        }

        (await PickAsync("ada", "file-one,file-two")).Should().BeNull();
        (await PickAsync("bo", "file-three")).Should().BeNull();
        (await PickAsync("ada", "file-two,file-four")).Should().BeNull();
        harness.Provider.Revocations.Should().BeEmpty();
        (await PickAsync("cy", "")).Should().Be("denied", "nothing was picked");
        harness.Provider.Revocations.Should().Equal(harness.Provider.Tokens.RefreshToken);

        var listed = await client.GetFromJsonAsync<JsonElement>(harness.CredentialsPath());
        listed.EnumerateArray().Select(a => (a.GetProperty("label").GetString(),
                string.Join(' ', a.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()))))
            .Should().BeEquivalentTo([("Google (ada)", "file-two file-four file-one"), ("Google (bo)", "file-three")]);

        harness.Access.Role = WorkspaceRole.Viewer;
        var forAViewer = await client.GetFromJsonAsync<JsonElement>(harness.CredentialsPath());
        forAViewer.EnumerateArray().Should().OnlyContain(a => a.GetProperty("files").ValueKind == JsonValueKind.Null, "they can't use them");
    }

    [Fact]
    public async Task Callback_RefusesAStateThatWasTampered_Expired_OrForAnotherProvider()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        var tampered = await harness.AuthorizeAsync(client);
        var flipped = tampered.State[..5] + (tampered.State[5] == 'A' ? 'B' : 'A') + tampered.State[6..];
        Reason(await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(flipped)}", tampered.Cookie)).Should().Be("invalid_state");

        var expired = await harness.AuthorizeAsync(client);
        harness.Time.Advance(TimeSpan.FromMinutes(11));
        Reason(await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(expired.State)}", expired.Cookie)).Should().Be("invalid_state");

        harness.Provider.Exchanges.Should().BeEmpty();
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task Callback_RefusesAMissingOrAnotherBrowsersCookie()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        // An attacker starts a flow for their project; the victim's browser holds a nonce of its own.
        var attacker = await harness.AuthorizeAsync(client);
        var victim = await harness.AuthorizeAsync(client);

        Reason(await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(attacker.State)}", cookieValue: null)).Should().Be("invalid_state");
        Reason(await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(attacker.State)}", victim.Cookie)).Should().Be("invalid_state");

        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("error=access_denied")]
    [InlineData("error=server_error&error_description=echo%20of%20the%20secret")]
    [InlineData("")]
    public async Task Callback_AnErrorOrAMissingCode_IsAFixedReason(string query)
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        var flow = await harness.AuthorizeAsync(client);

        var response = await harness.CallbackAsync(client, $"{query}&state={Uri.EscapeDataString(flow.State)}", flow.Cookie);

        response.Headers.Location!.ToString().Should().StartWith($"{PublicUrl}/connected?connector=google&result=error");
        Reason(response).Should().Be("denied");
        response.Headers.Location!.ToString().Should().NotContain("secret");
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task Callback_AFailedExchange_StoresNothing()
    {
        var harness = new Harness();
        harness.Provider.ExchangeFailure = new InvalidOperationException("Google refused the token request (invalid_client).");
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        var flow = await harness.AuthorizeAsync(client);

        Reason(await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(flow.State)}", flow.Cookie)).Should().Be("token_exchange_failed");
        harness.Accounts.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task Callback_RechecksAccess_ForThePersonTheStateNames()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        var flow = await harness.AuthorizeAsync(client);
        harness.Access.Role = WorkspaceRole.Viewer;

        var response = await harness.CallbackAsync(client, $"code=c&state={Uri.EscapeDataString(flow.State)}", flow.Cookie);

        Reason(response).Should().Be("forbidden");
        harness.Provider.Exchanges.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkspaceRole.Viewer, HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.NotFound)]
    public async Task Authorize_ForAViewerOrAnotherWorkspacesProject_IsRefused(WorkspaceRole? role, HttpStatusCode status)
    {
        var harness = new Harness();
        harness.Access.Role = role;
        await using var factory = harness.Factory();

        var response = await harness.Browser(factory).GetAsync($"/api/connectors/google/authorize?projectId={harness.ProjectId}");

        response.StatusCode.Should().Be(status);
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_WithoutWhatTheServerNeeds_SaysWhichProblem()
    {
        var unconfigured = new Harness();
        unconfigured.Provider.Client = null;
        await using (var factory = unconfigured.Factory())
            (await Problem(await unconfigured.Browser(factory).GetAsync($"/api/connectors/google/authorize?projectId={unconfigured.ProjectId}")))
                .Should().Be((503, "connector-not-configured"));

        var harness = new Harness();
        await using (var factory = harness.Factory())
        {
            var client = harness.Browser(factory);
            (await Problem(await client.GetAsync($"/api/connectors/jira/authorize?projectId={harness.ProjectId}")))
                .Should().Be((422, "credential-kind-not-allowed"), "Jira connects with a pasted token");
            (await client.GetAsync($"/api/connectors/nobody/authorize?projectId={harness.ProjectId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/api/connectors/google/authorize")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Credentials_ListedForAnyMember_WithoutTokens()
    {
        var harness = new Harness();
        var other = Guid.NewGuid();
        harness.Accounts.Add(harness.ProjectId, ConnectorType.GoogleDrive, signedIn: true, connectedBy: other);
        harness.Access.Role = WorkspaceRole.Viewer;
        await using var factory = harness.Factory();

        var response = await harness.Browser(factory).GetAsync(harness.CredentialsPath());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("access-1").And.NotContain("refresh-1");
        var item = JsonDocument.Parse(body).RootElement.EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("provider").GetString().Should().Be("google");
        item.GetProperty("kind").GetString().Should().Be("OAuth");
        item.GetProperty("status").GetString().Should().Be("Active");
        item.GetProperty("canDisconnect").GetBoolean().Should().BeFalse("a Viewer can't");
        item.GetProperty("connectedBy").GetProperty("id").GetGuid().Should().Be(other);
    }

    [Fact]
    public async Task PuttingAToken_ChecksItFirst_AndAnswers201ThenThe200OfAnUpdate()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        var created = await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "secret_notion_token", metadata = new { } });
        var updated = await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "secret_notion_token_2" });
        var refused = await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "refused-token" });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Problem(refused)).Should().Be((422, "credential-rejected"));
        foreach (var response in new[] { created, updated, refused })
            (await response.Content.ReadAsStringAsync()).Should().NotContain("secret_notion_token");
        var body = await updated.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("provider").GetString(), body.GetProperty("kind").GetString(), body.GetProperty("account").GetString(),
            body.GetProperty("canDisconnect").GetBoolean()).Should().Be(("notion", "Token", "Acme", true));
        harness.Checker.Checks.Select(c => c.Token).Should().Equal("secret_notion_token", "secret_notion_token_2", "refused-token");
        harness.Accounts.Connected[harness.Accounts.Accounts.Should().ContainSingle().Subject.Id].Key.Should().Be("secret_notion_token_2");
    }

    [Fact]
    public async Task ARefusedToken_SaysConnect_OnAFirstConnect_AndReconnect_WhenItWouldReplaceOne()
    {
        var harness = new Harness();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        var first = await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "refused-token" });
        (await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "secret_notion_token" })).StatusCode.Should().Be(HttpStatusCode.Created);
        var replacing = await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "refused-token" });

        foreach (var (response, detail) in new[] { (first, "Couldn't connect Notion: the token was refused."), (replacing, "Reconnect Notion: the token was refused.") })
        {
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            (problem.GetProperty("type").GetString(), problem.GetProperty("detail").GetString()).Should().Be(("credential-rejected", detail));
        }
        harness.Accounts.Accounts.Should().ContainSingle("the refused token replaced nothing");
    }

    [Fact]
    public async Task PuttingAToken_ForAnOAuthOnlyProvider_OrAsAViewer_OrWithoutAKey_IsRefused()
    {
        var harness = new Harness();
        await using (var factory = harness.Factory())
        {
            var client = harness.Browser(factory);
            (await Problem(await client.PutAsJsonAsync(harness.CredentialsPath("google"), new { token = "ya29" }))).Should().Be((422, "credential-kind-not-allowed"));
            (await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "two words" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        var viewer = new Harness();
        viewer.Access.Role = WorkspaceRole.Viewer;
        await using (var factory = viewer.Factory())
            (await viewer.Browser(factory).PutAsJsonAsync(viewer.CredentialsPath("notion"), new { token = "t" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        viewer.Checker.Checks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkspaceRole.Owner, false, HttpStatusCode.NoContent)]
    [InlineData(WorkspaceRole.Admin, false, HttpStatusCode.NoContent)]
    [InlineData(WorkspaceRole.Member, true, HttpStatusCode.NoContent)]
    [InlineData(WorkspaceRole.Member, false, HttpStatusCode.Forbidden)]
    [InlineData(WorkspaceRole.Viewer, true, HttpStatusCode.Forbidden)]
    public async Task Disconnecting_IsForWhoConnectedIt_AnOwnerOrAnAdmin(WorkspaceRole role, bool connectedByCaller, HttpStatusCode status)
    {
        var harness = new Harness();
        harness.Access.Role = role;
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);
        var me = await harness.CallerIdAsync(factory, client);
        var account = harness.Accounts.Add(harness.ProjectId, ConnectorType.GoogleDrive, signedIn: true, connectedBy: connectedByCaller ? me : Guid.NewGuid());

        var response = await client.DeleteAsync(harness.CredentialsPath(account.Id.ToString()));

        response.StatusCode.Should().Be(status);
        harness.Accounts.Accounts.Should().HaveCount(status == HttpStatusCode.NoContent ? 0 : 1);
    }

    [Fact]
    public async Task Disconnecting_WhatIsntThere_IsNotFound()
    {
        var harness = new Harness();
        var gitHub = harness.Accounts.Add(harness.ProjectId, ConnectorType.GitHub).Id.ToString();
        var elsewhere = harness.Accounts.Add(Guid.NewGuid(), ConnectorType.GitHub).Id.ToString();
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        (await client.DeleteAsync(harness.CredentialsPath(gitHub))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(harness.CredentialsPath(gitHub))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync(harness.CredentialsPath(elsewhere))).StatusCode.Should().Be(HttpStatusCode.NotFound, "it's another project's");
    }

    [Fact]
    public async Task CredentialRoutes_ForAnotherWorkspacesProject_AreNotFound()
    {
        var harness = new Harness();
        harness.Access.Role = null;
        await using var factory = harness.Factory();
        var client = harness.Browser(factory);

        (await client.GetAsync(harness.CredentialsPath())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync(harness.CredentialsPath("notion"), new { token = "t" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync(harness.CredentialsPath(Guid.NewGuid().ToString()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static string? Reason(HttpResponseMessage response) =>
        HttpUtility.ParseQueryString(response.Headers.Location!.Query)["reason"];

    private static string SetCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(Cookie + "=", StringComparison.Ordinal));

    private static async Task<(int, string?)> Problem(HttpResponseMessage response) =>
        ((int)response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());

    private sealed class Harness
    {
        public Guid ProjectId { get; } = Guid.NewGuid();
        public SwitchableAccess Access { get; } = new();
        public FakeOutsideAccounts Accounts { get; } = new();
        public FakeOAuthProvider Provider { get; } = new();
        public FakeTokenChecker Checker { get; } = new();
        public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));

        public ArxticApiFactory Factory() =>
            new(
                new Dictionary<string, string?> { ["App:PublicUrl"] = PublicUrl, ["App:SigningSecret"] = TestCredentials.Secret },
                services =>
                {
                    services.AddSingleton<IAccessControlService>(Access);
                    services.AddSingleton<ISourceRepository>(new InMemorySourceRepository());
                    services.AddFakeAccounts(Accounts);
                    // The fake stands in for the services people sign in at, none of which is set up here.
                    services.RemoveAll<OAuthProvider>();
                    services.AddSingleton<OAuthProvider>(Provider);
                    // The fake stands in for the real checkers (Notion's would call Notion).
                    services.RemoveAll<ITokenCredentialChecker>();
                    services.AddSingleton<ITokenCredentialChecker>(Checker);
                    services.AddSingleton<TimeProvider>(Time);
                });

        /// <summary>A browser: no automatic redirects, cookies sent by hand.</summary>
        public HttpClient Browser(ArxticApiFactory factory) =>
            factory.SignedIn("user|olivia", "Olivia", new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri(PublicUrl) });

        public string CredentialsPath(string? which = null) =>
            $"/api/workspaces/acme/projects/{ProjectId}/credentials" + (which is null ? "" : $"/{which}");

        public async Task<(string State, string Cookie, string Challenge)> AuthorizeAsync(HttpClient client)
        {
            var response = await client.GetAsync($"/api/connectors/google/authorize?projectId={ProjectId}");
            response.EnsureSuccessStatusCode();
            var url = new Uri((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authorizeUrl").GetString()!);
            var cookie = SetCookie(response).Split(';')[0][(Cookie.Length + 1)..];
            var query = HttpUtility.ParseQueryString(url.Query);
            return (query["state"]!, cookie, query["code_challenge"]!);
        }

        public Task<HttpResponseMessage> CallbackAsync(HttpClient client, string query, string? cookieValue)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/connectors/google/callback?{query}");
            if (cookieValue is not null)
                request.Headers.Add("Cookie", $"{Cookie}={cookieValue}");
            return client.SendAsync(request);
        }

        /// <summary>The signed-in user's id, after one request has provisioned them.</summary>
        public async Task<Guid> CallerIdAsync(ArxticApiFactory factory, HttpClient client)
        {
            await client.GetAsync(CredentialsPath());
            return factory.Users.Users.Single().Id;
        }
    }

    /// <summary>One role (or none) in the workspace <c>acme</c>, changeable mid-test.</summary>
    private sealed class SwitchableAccess : IAccessControlService
    {
        public WorkspaceRole? Role { get; set; } = WorkspaceRole.Owner;
        public Workspace Workspace { get; } = TestWorkspaces.Team();

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult(Role is { } r ? new WorkspaceMembership(Workspace, r) : null);
        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Role is { } r ? new WorkspaceMembership(Workspace, r) : null);
        public Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Role is { } r ? new ProjectMembership(FakeAccessControl.ProjectWith(projectId, "Roadmap", Workspace.Id, userId), Workspace, r) : null);
    }
}
