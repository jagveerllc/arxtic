using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Worker;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// The activity log on a real database (the Workspaces context's migration, CONTRACTS C50): the API's changes are
/// written past the change tracker and read back newest first in pages, the prune sweep drops entries older than a year,
/// and erasing an account keeps a team's entries without the person (C50.5). Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresWorkspaceActivityTests
{
    [PostgresFact]
    public async Task Changes_AreWrittenAndReadBack_AndOldOnesArePruned()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var (project, document) = await CreateDocumentAsync(alice, "acme", "Brief");

        (await alice.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/link", new { access = "View" })).EnsureSuccessStatusCode();
        (await alice.DeleteAsync($"/api/workspaces/acme/documents/{document}/link")).EnsureSuccessStatusCode();
        var made = await alice.PostAsJsonAsync("/api/workspaces/acme/api-keys", new { name = "Claude", scopes = new[] { "read" } });
        made.StatusCode.Should().Be(HttpStatusCode.Created, await made.Content.ReadAsStringAsync());
        var keyId = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetProperty("id").GetGuid();
        (await alice.DeleteAsync($"/api/workspaces/acme/api-keys/{keyId}")).EnsureSuccessStatusCode();
        (await alice.PostAsync($"/api/workspaces/acme/projects/{project}/export", null)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await alice.PostAsync("/api/workspaces/acme/export", null)).StatusCode.Should().Be(HttpStatusCode.Created);

        var log = await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/activity");
        var items = log.GetProperty("items").EnumerateArray().ToList();
        items.Select(e => e.GetProperty("action").GetString()).Should().Equal(
            "export.requested", "export.requested", "agent_token.revoked", "agent_token.created", "link.revoked", "link.created");
        items.Should().AllSatisfy(e => e.GetProperty("actor").GetProperty("name").GetString().Should().Be("Alice"));
        items[0].GetProperty("target").ValueKind.Should().Be(JsonValueKind.Null, "the whole workspace was exported");
        items[1].GetProperty("target").GetProperty("label").GetString().Should().Be("Roadmap");
        items[1].GetProperty("target").GetProperty("exists").GetBoolean().Should().BeTrue();
        items[5].GetProperty("target").GetProperty("label").GetString().Should().Be("Brief");
        items[5].GetProperty("to").GetString().Should().Be("View");
        items[^1].GetProperty("at").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        var first = await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/activity?limit=3&category=sharing");
        first.GetProperty("items").GetArrayLength().Should().Be(2);
        first.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        var page = await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/activity?limit=3");
        var cursor = page.GetProperty("nextCursor").GetString();
        var next = await alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/activity?limit=3&cursor={cursor}");
        next.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("action").GetString())
            .Should().Equal("agent_token.created", "link.revoked", "link.created");

        await database.ExecuteAsync("UPDATE workspace_activity SET occurred_at = now() - interval '366 days' WHERE action = 'link.created'");
        await SweepAsync(factory);
        (await database.ScalarAsync("SELECT count(*) FROM workspace_activity")).Should().Be(5);
        (await database.ScalarAsync("SELECT count(*) FROM workspace_activity WHERE action = 'link.created'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task AnErasedAccount_LeavesTeamEntriesWithoutThePerson_AndTakesItsOwnTokensAndAccounts()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var ada = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", TestWorkspaces.Claim(TestWorkspaces.PersonalEntry("ada"), TestWorkspaces.TeamEntry()), name: "Ada"));
        var bob = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob", TestWorkspaces.Claim(TestWorkspaces.TeamEntry(role: "member")), name: "Bob"));
        var (_, mine) = await CreateDocumentAsync(ada, "ada", "Mine");
        var (_, ours) = await CreateDocumentAsync(ada, "acme", "Ours");
        (await ada.PutAsJsonAsync($"/api/workspaces/ada/documents/{mine}/link", new { access = "View" })).EnsureSuccessStatusCode();
        (await ada.PutAsJsonAsync($"/api/workspaces/acme/documents/{ours}/link", new { access = "View" })).EnsureSuccessStatusCode();
        (await bob.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var adaId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|ada'");
        var bobId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'");
        var acme = await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'");
        // Entries about her API key and connected account, and Bob revoking her key: they go with her.
        await database.ExecuteAsync($"""
            INSERT INTO workspace_activity (workspace_id, occurred_at, action, actor_user_id, person_user_id, target_kind, target_id, target_label, subject, to_value)
            VALUES ('{acme}', now(), 'agent_token.created', '{adaId}', NULL, 'agent_token', gen_random_uuid(), 'Ada laptop', NULL, 'read'),
                   ('{acme}', now(), 'account.connected', '{adaId}', NULL, 'project', gen_random_uuid(), 'Ours project', 'github', 'GitHub (ada)'),
                   ('{acme}', now(), 'agent_token.revoked', '{bobId}', '{adaId}', 'agent_token', gen_random_uuid(), 'Ada laptop', NULL, NULL),
                   ('{acme}', now(), 'share.added', '{bobId}', '{adaId}', 'document', '{ours}', 'Ours', NULL, 'Comment')
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IAccountEraser>().EraseAsync("user|ada", CancellationToken.None);

        (await database.ScalarAsync("SELECT count(*) FROM workspace_activity w JOIN \"Workspaces\" s ON s.\"Id\" = w.workspace_id WHERE s.\"ExternalId\" = 'ws_ada'"))
            .Should().Be(0, "her Personal workspace's log goes with it");
        (await database.TextAsync($"SELECT string_agg(action, ',' ORDER BY id) FROM workspace_activity WHERE workspace_id = '{acme}'"))
            .Should().Be("link.created,share.added");
        (await database.ScalarAsync($"SELECT count(*) FROM workspace_activity WHERE actor_user_id = '{adaId}' OR person_user_id = '{adaId}'")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM workspace_activity WHERE action = 'link.created' AND actor_user_id IS NULL AND target_label = 'Ours'"))
            .Should().Be(1, "the team keeps what happened, by a former member");
    }

    private static ArxticApiFactory Factory(TemporaryDatabase database)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = database.ConnectionString,
            ["Database:Migrate"] = "startup",
            ["App:Role"] = "api"
        };
        var collab = new FakeCollabClient
        {
            OnCreate = (id, _) => database.ExecuteAsync(
                $"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
        };
        return new ArxticApiFactory(settings, services =>
        {
            services.AddSingleton<ICollabClient>(collab);
        }, inMemoryUsers: false);
    }

    private static async Task<(Guid Project, Guid Document)> CreateDocumentAsync(HttpClient client, string slug, string title)
    {
        var name = slug == "acme" && title == "Brief" ? "Roadmap" : $"{title} project";
        var project = (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (project, (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    private static async Task SweepAsync(ArxticApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        foreach (var sweep in scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<WorkspaceActivityPruneSweep>())
            await sweep.SweepAsync(CancellationToken.None);
    }
}
