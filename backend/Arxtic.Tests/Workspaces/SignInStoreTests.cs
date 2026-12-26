using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Infrastructure.Workspaces;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.TestSupport.TestWorkspaces;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// The app's copy of people and workspaces on a real database (<see cref="SignInStore"/>), through the API: what a token
/// lists is the whole truth about its person, the newest one wins, and a workspace never goes back to an older revision.
/// Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class SignInStoreTests : IAsyncLifetime
{
    private static readonly string Ada = PersonalEntry("ada", Limited("projects", 1));

    private TemporaryDatabase _database = null!;
    private ArxticApiFactory _factory = null!;

    public Task InitializeAsync()
    {
        _database = TemporaryDatabase.Create();
        _factory = Factory(_database);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task WithoutTheClaim_TheAccountIsntReady_AndNothingChanges()
    {
        var response = await Client("user|ada", claim: null).GetAsync("/api/workspaces");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("account-not-ready", problem.GetProperty("type").GetString());
        Assert.StartsWith(FakeAccounts.Url, problem.GetProperty("links").GetProperty("account").GetString());

        await ListAsync("user|ada", Claim(Ada));
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("user|ada", claim: null).GetAsync("/api/workspaces")).StatusCode);
        Assert.Equal(1, await _database.ScalarAsync("SELECT count(*) FROM \"WorkspaceMembers\""));
    }

    [PostgresFact]
    public async Task TheListIsTheWholeTruth_ButWorkspacesStay()
    {
        var both = await ListAsync("user|ada", Claim(Ada, TeamEntry(role: "admin")));
        Assert.Equal([("ws_ada", "ada", "Owner"), ("ws_acme", "acme", "Admin")], both.Select(w => (w.Id, w.Slug, w.Role)));

        // Another role.
        Assert.Equal("Viewer", (await ListAsync("user|ada", Claim(Ada, TeamEntry(role: "viewer"))))[1].Role);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("user|ada", Claim(Ada, TeamEntry(role: "viewer")))
            .PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "No" })).StatusCode);

        // No longer listed: the membership goes, the workspace stays.
        Assert.Single(await ListAsync("user|ada", Claim(Ada)));
        Assert.Equal(HttpStatusCode.NotFound, (await Client("user|ada", Claim(Ada)).GetAsync("/api/workspaces/acme/projects")).StatusCode);
        Assert.Equal(1, await _database.ScalarAsync("SELECT count(*) FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'"));

        Assert.Empty(await ListAsync("user|ada", Claim()));
    }

    [PostgresFact]
    public async Task TheNewestTokenWins_OnEveryReplica()
    {
        // All from one instant: under load a host can take minutes to start.
        var start = DateTime.UtcNow.AddMinutes(-3);
        var (viewer, admin) = (Claim(Ada, TeamEntry(role: "viewer")), Claim(Ada, TeamEntry(role: "admin")));
        await using var other = Factory(_database);

        await ListAsync("user|ada", viewer, start);
        Assert.Equal("Admin", (await ListAsync("user|ada", admin, start.AddMinutes(1), other))[1].Role);
        // One from before that still arrives, then a newer one takes the role back.
        Assert.Equal("Admin", (await ListAsync("user|ada", Claim(Ada), start.AddSeconds(30)))[1].Role);
        Assert.Equal("Viewer", (await ListAsync("user|ada", viewer, start.AddMinutes(2)))[1].Role);
        Assert.Equal("Viewer", (await ListAsync("user|ada", admin, start.AddMinutes(1), other))[1].Role);
    }

    [PostgresFact]
    public async Task AnOlderRevision_NeverUndoesANewerOne()
    {
        var now = DateTime.UtcNow;
        await ListAsync("user|ada", Claim(Ada, Acme("acme-inc", "Acme Inc", Everything, revision: 8)), now.AddMinutes(-4));

        // Bob's token is newer, but it was made from what Accounts knew before.
        var acme = Assert.Single(await ListAsync("user|bob", Claim(Acme("acme", "Acme", NoFeatures, revision: 7)), now));
        Assert.Equal(("acme-inc", "Acme Inc", "team", "Member"), (acme.Slug, acme.Name, acme.Tier, acme.Role));
        acme = Assert.Single(await ListAsync("user|carol", Claim(Acme("acme", "Acme", NoFeatures, revision: 9)), now.AddMinutes(-2)));
        Assert.Equal(("acme", "Acme", "free"), (acme.Slug, acme.Name, acme.Tier));
    }

    [PostgresFact]
    public async Task SlugsMoveToWhoeverAccountsNames()
    {
        await ListAsync("user|ada", Claim(Ada, TeamEntry("acme"), TeamEntry("beta")));

        // Two teams swapped theirs.
        var swapped = await ListAsync("user|ada", Claim(Ada,
            Entry("team", "ws_acme", "beta", "Acme", "owner", Everything, 2), Entry("team", "ws_beta", "acme", "Beta", "owner", Everything, 2)));
        Assert.Equal([("ws_acme", "beta"), ("ws_ada", "ada"), ("ws_beta", "acme")], swapped.Select(w => (w.Id, w.Slug)).Order());

        // Accounts gave Beta's slug to a team of Bob's, and nobody of Beta signed in since: it answers to a slug of its own
        // until someone does.
        Assert.Equal("acme", Assert.Single(await ListAsync("user|bob", Claim(Entry("team", "ws_bobs", "acme", "Bob's", "owner", Everything, 1)))).Slug);
        Assert.StartsWith("acme-", await _database.TextAsync("SELECT \"Slug\" FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_beta'"));
        var renamed = await ListAsync("user|carol", Claim(Entry("team", "ws_beta", "beta-two", "Beta", "member", Everything, 3)));
        Assert.Equal("beta-two", Assert.Single(renamed).Slug);
    }

    [PostgresTheory]
    [InlineData("""{"not":"an array"}""")]
    [InlineData("""[{"id":"ws_x","slug":"xyz","name":"X","kind":"team","role":"superuser"}]""")]
    [InlineData("\"not json at all\"")]
    public async Task AClaimThatIsWrong_ChangesNothing(string wrong)
    {
        await ListAsync("user|ada", Claim(Ada, TeamEntry()));

        await Client("user|ada", wrong).GetAsync("/api/workspaces");

        Assert.Equal(2, await _database.ScalarAsync("SELECT count(*) FROM \"WorkspaceMembers\""));
    }

    [PostgresFact]
    public async Task FirstRequestsTogether_MakeOnePerson()
    {
        var client = Client("user|ada", Claim(Ada, TeamEntry()));

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.GetAsync("/api/workspaces")));

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        Assert.Equal(1, await _database.ScalarAsync("SELECT count(*) FROM \"Users\""));
        Assert.Equal(2, await _database.ScalarAsync("SELECT count(*) FROM \"WorkspaceMembers\""));
    }

    [PostgresFact]
    public async Task ThePlanDecides_WhatAWorkspaceMayDo()
    {
        // This one has another product, not this app.
        var client = Client("user|ada", Claim(Ada, Entry("team", "ws_acme", "acme", "Acme", "member", plan: null, 1)));
        var response = await client.GetAsync("/api/workspaces/acme/projects");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("product-not-included", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());

        (await client.PostAsJsonAsync("/api/workspaces/ada/projects", new { name = "One" })).EnsureSuccessStatusCode();
        response = await client.PostAsJsonAsync("/api/workspaces/ada/projects", new { name = "Two" });
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal("limit-reached", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());
    }

    [PostgresFact]
    public async Task GitHubAuthorizeAndJobStreams_GetTheWorkspaceChecksToo()
    {
        var included = Client("user|ada", Claim(Ada, TeamEntry(role: "member")));
        var project = await (await included.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" })).Content.ReadFromJsonAsync<JsonElement>();
        var projectId = project.GetProperty("id").GetString();
        // A job on the project (ProjectTargetJobs resolves its workspace).
        var jobId = Guid.NewGuid();
        await _database.ExecuteAsync($"""
            INSERT INTO "UpdateJobs" ("Id", "Kind", "TargetId", "Trigger", "ScheduledFor", "Status", "AttemptCount", "MaxAttempts", "Postponements", "CreatedAtUtc")
            VALUES ('{jobId}', 'RunSection', '{projectId}', 'Manual', now(), 'Done', 1, 3, 0, now());
            """);
        var streamed = await included.GetAsync($"/api/jobs/{jobId}/stream");
        Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        Assert.Contains("event: succeeded", await streamed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound,
            (await Client("user|eve", Claim(PersonalEntry("eve"))).GetAsync($"/api/jobs/{jobId}/stream")).StatusCode);

        // A later token: the team no longer includes the app.
        var excluded = Client("user|ada", Claim(Ada, Entry("team", "ws_acme", "acme", "Acme", "member", plan: null, 2)));
        foreach (var url in new[] { $"/api/connectors/github/authorize?projectId={projectId}", $"/api/jobs/{jobId}/stream" })
        {
            var refused = await excluded.GetAsync(url);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("product-not-included", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());
        }
    }

    private static string Acme(string slug, string name, string plan, long revision) =>
        Entry("team", "ws_acme", slug, name, "member", plan, revision);

    private sealed record Listed(string Id, string Slug, string Name, string Role, string Tier);

    /// <summary>What the API lists for a token with this claim, in its order.</summary>
    private async Task<IReadOnlyList<Listed>> ListAsync(string sub, string claim, DateTime? issuedAt = null, ArxticApiFactory? replica = null)
    {
        var client = OidcTestTokens.Client(replica ?? _factory, OidcTestTokens.Token(sub, claim, issuedAt));
        return (await client.GetFromJsonAsync<JsonElement>("/api/workspaces")).EnumerateArray()
            .Select(w => new Listed(
                w.GetProperty("externalId").GetString()!, w.GetProperty("slug").GetString()!, w.GetProperty("name").GetString()!,
                w.GetProperty("role").GetString()!, w.GetProperty("entitlements").GetProperty("tier").GetString()!))
            .ToList();
    }

    private HttpClient Client(string sub, string? claim) => OidcTestTokens.Client(_factory, OidcTestTokens.Token(sub, claim));

    private static ArxticApiFactory Factory(TemporaryDatabase database) =>
        new(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["GitHub:App:AppId"] = "1001",
                ["GitHub:App:Slug"] = "arxtic-test",
                ["GitHub:App:ClientId"] = "Iv1.test",
                ["GitHub:App:ClientSecret"] = "app-client-secret",
                ["GitHub:App:PrivateKey"] = Connectors.GitHubAppTests.App().App.PrivateKey,
                ["GitHub:App:WebhookSecret"] = "app-webhook-secret"
            },
            // Ahead of the real handlers, which would look for a section with the project's id.
            services => services.Insert(0, ServiceDescriptor.Scoped<IJobHandler, ProjectTargetJobs>()),
            inMemoryUsers: false);

    /// <summary>Jobs whose target is a project, so a job stream has a workspace to check.</summary>
    private sealed class ProjectTargetJobs(IProjectRepository projects) : IJobHandler
    {
        public bool CanRun(UpdateJob job) => true;
        public Task RunAsync(UpdateJob job, CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) =>
            (await projects.GetByIdAsync(job.TargetId, cancellationToken))?.WorkspaceId;
    }
}
