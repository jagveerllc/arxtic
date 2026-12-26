using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Agents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Agents;

/// <summary>
/// API keys (CONTRACTS C27.2): who has them, what each opens, and what a role leaves of it. How they are made, kept and
/// refused is tested in the shared packages.
/// </summary>
public sealed class ApiKeyTests
{
    private static async Task<string> Issue(McpHarness h, string[]? scopes = null)
    {
        var response = await h.As(h.Member).PostAsJsonAsync(h.Url("api-keys"), new { name = "Reports", scopes });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (response.Headers.CacheControl?.NoStore).Should().BeTrue();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        token.Should().MatchRegex("^arxtic_key_[A-Za-z0-9_-]{43}$");
        return token;
    }

    private static HttpClient WithKey(ArxticApiFactory factory, string key)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    [Fact]
    public async Task Default_key_reads_one_workspace_over_http_and_mcp()
    {
        await using var h = new McpHarness();
        var id = await h.Tools.Collaboration.DocumentAsync();
        h.Factory.Workspaces.AddMember(h.Other, h.Member, WorkspaceRole.Member);
        var other = await h.Tools.Live.CreateDocumentAsync(as_: h.Outsider, project: h.Tools.Live.Elsewhere);
        var token = await Issue(h);
        h.Stored(token).Scopes.Should().Equal("read");
        using var http = WithKey(h.Factory, token);
        foreach (var path in new[] { "projects", $"projects/{h.Tools.Live.Roadmap.Id}", "documents", $"documents/{id}",
                     "search?q=pricing", $"documents/{id}/comments", $"documents/{id}/export?format=md" })
            (await http.GetAsync(h.Url(path))).StatusCode.Should().Be(HttpStatusCode.OK, path);

        (await h.PostAsync(token, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await http.GetAsync(h.Url("documents", h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync(h.Url($"documents/{other}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync(h.Url($"projects/{h.Tools.Live.Elsewhere.Id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await http.GetAsync(h.Url($"documents/{id}/export?format=html"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PostAsJsonAsync(h.Url($"documents/{id}/comments"), new { body = "Hello" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PostAsJsonAsync(h.Url("documents"), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Mcp_lists_only_effective_actions_and_refuses_hidden_calls()
    {
        await using var h = new McpHarness();
        var key = await Issue(h, ["read", "comment"]);
        async Task<Dictionary<string, JsonElement>> List(string bearer)
        {
            var response = await h.PostAsync(bearer, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await McpHarness.ReadMessageAsync(response);
            return json.GetProperty("result").GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        }
        var tools = await List(key);
        tools.Keys.Should().Contain("read_document").And.Contain("comment").And.Contain("reply")
            .And.NotContain("apply_edits").And.NotContain("read_source");
        tools["read_document"].TryGetProperty("_meta", out _).Should().BeFalse("keys do not use OAuth or its preview resource");
        h.SetRole(h.Member, WorkspaceRole.Viewer);
        (await List(key)).Keys.Should().NotContain("comment");
        var refusal = await h.PostAsync(key, new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "comment", arguments = new { } }
        });
        var result = (await McpHarness.ReadMessageAsync(refusal)).GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("insufficient-scope");
    }

    [Fact]
    public async Task Disabling_mcp_leaves_the_scoped_http_api_available()
    {
        await using var h = new McpHarness(new() { ["Features:mcp"] = "false" });
        var key = await Issue(h);
        using var http = WithKey(h.Factory, key);
        (await http.GetAsync(h.Url("documents"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.PostAsync(key, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Even_all_scopes_cannot_manage_credentials_issue_collab_tokens_or_use_interactive_routes()
    {
        await using var h = new McpHarness();
        var token = await Issue(h, ["read", "comment", "apply", "suggest", "manage"]);
        using var http = WithKey(h.Factory, token);
        foreach (var path in new[] { "api-keys", "members" })
        {
            (await http.GetAsync(h.Url(path))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await http.PostAsJsonAsync(h.Url(path), new { name = "Nested" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        (await http.DeleteAsync(h.Url($"api-keys/{h.Stored(token).Id}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.GetAsync("/api/workspaces")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PostAsJsonAsync(h.Url($"documents/{Guid.NewGuid()}/collab-token"), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Apply_and_comment_are_independent_and_the_persons_current_role_caps_them()
    {
        await using var h = new McpHarness();
        var projectId = h.Tools.Live.Roadmap.Id;
        using var apply = WithKey(h.Factory, await Issue(h, ["read", "apply"]));
        (await apply.PostAsJsonAsync(h.Url("projects"), new { name = "New project" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var doc = await apply.PostAsJsonAsync(h.Url("documents"), new { projectId, title = "Page", content = new { markdown = "# Hello\nStarter text" } });
        doc.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await doc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var live = await apply.PostAsJsonAsync(h.Url("documents"), new { projectId, title = "Page", content = new { templateKey = "weekly" } });
        live.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var route = h.Url($"documents/{id}/comments");
        var body = h.Tools.Collaboration.AnchoredOn(id, "Review this");
        (await apply.PostAsJsonAsync(route, body)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var comment = WithKey(h.Factory, await Issue(h, ["read", "comment"]));
        var start = await comment.PostAsJsonAsync(route, body);
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        var thread = await start.Content.ReadFromJsonAsync<JsonElement>();
        thread.GetProperty("comments")[0].GetProperty("viaAgent").GetString().Should().Be("Reports");
        var reply = await comment.PostAsJsonAsync(h.Url($"comment-threads/{thread.GetProperty("id").GetGuid()}/replies"), new { body = "Second thought" });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("viaAgent").GetString().Should().Be("Reports");
        h.SetRole(h.Member, WorkspaceRole.Viewer);
        (await comment.GetAsync(h.Url($"documents/{id}"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await comment.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "viewers do not see private comment threads");
        (await comment.PostAsJsonAsync(route, body)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        h.RemoveMember(h.Member);
        (await comment.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Viewers_make_keys_that_read_and_members_keys_with_every_scope()
    {
        await using var h = new McpHarness();
        await h.TokenAsync(h.Viewer, ["read"]);
        var refused = await h.As(h.Viewer).PostAsJsonAsync(h.Url("api-keys"), new { name = "More", scopes = new[] { "read", "comment" } });
        refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("scope-not-allowed");
        problem.GetProperty("allowed").EnumerateArray().Select(s => s.GetString()).Should().Equal("read");
        await h.TokenAsync(h.Member);
    }

    [Fact]
    public async Task Members_see_and_revoke_their_own_keys_and_owners_and_admins_everyones()
    {
        await using var h = new McpHarness();
        var max = await h.TokenAsync(h.Member, ["read"], name: "Max's");
        var olivia = await h.TokenAsync(h.Owner, ["read"], name: "Olivia's");
        await h.TokenAsync(h.Outsider, ["read"], h.Other, name: "Elsewhere");

        async Task<IEnumerable<(string?, string?)>> ListAsync(User user) =>
            (await h.As(user).GetFromJsonAsync<JsonElement>(h.Url("api-keys"))).GetProperty("items").EnumerateArray()
            .Select(k => (k.GetProperty("name").GetString(), k.GetProperty("owner").GetString())).ToList();
        (await ListAsync(h.Member)).Should().Equal(("Max's", null));
        (await ListAsync(h.Viewer)).Should().BeEmpty();
        (await ListAsync(h.Admin)).Should().BeEquivalentTo([("Max's", "Max"), ("Olivia's", "Olivia")]);

        async Task<HttpStatusCode> RevokeAsync(User user, string key) =>
            (await h.As(user).DeleteAsync(h.Url($"api-keys/{h.Stored(key).Id}"))).StatusCode;
        (await RevokeAsync(h.Member, olivia)).Should().Be(HttpStatusCode.NotFound);
        (await RevokeAsync(h.Outsider, max)).Should().Be(HttpStatusCode.NotFound);
        (await RevokeAsync(h.Admin, max)).Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(h.Owner)).Should().Equal(("Olivia's", "Olivia"));
    }

    [Fact]
    public async Task Nobody_outside_the_workspace_has_keys_there()
    {
        await using var h = new McpHarness();
        foreach (var user in new[] { h.Outsider, h.Tools.Collaboration.GuestCommenter })
        {
            (await h.As(user).GetAsync(h.Url("api-keys"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await h.As(user).PostAsJsonAsync(h.Url("api-keys"), new { name = "Claude" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Without_agents_in_the_plan_keys_stop_and_can_only_be_revoked()
    {
        await using var h = new McpHarness();
        var token = await Issue(h);
        using var http = WithKey(h.Factory, token);
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Without(EntitlementKeys.Features.Agents));
        (await http.GetAsync(h.Url("documents"))).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var refused = await h.As(h.Member).PostAsJsonAsync(h.Url("api-keys"), new { name = "Another" });
        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("feature").GetString().Should().Be("agents");
        (await h.As(h.Member).GetAsync(h.Url("api-keys"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.As(h.Member).DeleteAsync(h.Url($"api-keys/{h.Stored(token).Id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Everything);
        foreach (var gone in new[] { token, h.Expired() })
        {
            using var refusedKey = WithKey(h.Factory, gone);
            (await refusedKey.GetAsync(h.Url("documents"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    /// <summary>On a real database, with the one migration that makes the table.</summary>
    [PostgresFact]
    public async Task A_key_works_until_it_is_revoked_on_a_real_database()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(new()
        {
            ["ConnectionStrings:Database"] = database.ConnectionString,
            ["Database:Migrate"] = "startup",
            ["App:Role"] = "api"
        }, inMemoryUsers: false);
        using var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        const string keys = "/api/workspaces/acme/api-keys";
        var made = await (await alice.PostAsJsonAsync(keys, new { name = "Claude", scopes = new[] { "suggest", "read" } })).Content.ReadFromJsonAsync<JsonElement>();
        made.GetProperty("key").GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Equal("read", "suggest");
        using var http = WithKey(factory, made.GetProperty("secret").GetString()!);
        (await http.GetAsync("/api/workspaces/acme/projects")).StatusCode.Should().Be(HttpStatusCode.OK);
        var listed = (await alice.GetFromJsonAsync<JsonElement>(keys)).GetProperty("items")[0];
        listed.GetProperty("owner").GetString().Should().Be("Alice");
        listed.GetProperty("lastUsedAt").ValueKind.Should().Be(JsonValueKind.String);
        (await alice.DeleteAsync($"{keys}/{listed.GetProperty("id").GetGuid()}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await http.GetAsync("/api/workspaces/acme/projects")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Limits_are_shared_across_protocols()
    {
        await using var h = new McpHarness(new() { ["RateLimits:Agent"] = "2" });
        var key = await Issue(h, ["read", "apply"]);
        using var http = WithKey(h.Factory, key);
        (await http.PostAsJsonAsync(h.Url("projects"), new { name = "One" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await h.PostAsync(key, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await http.PostAsJsonAsync(h.Url("projects"), new { name = "Two" })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await h.PostAsync(key, McpHarness.Initialize())).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_key_opens_only_its_scoped_routes_and_other_bearers_nothing()
    {
        await using var factory = new ArxticApiFactory(configureServices: services =>
            services.AddSingleton<Arxtic.Domain.Projects.IProjectRepository>(new Fakes.InMemoryProjectRepository()));
        using var ada = factory.SignedIn("user|ada", "Ada", TestWorkspaces.PersonalEntry("ada"));
        const string root = "/api/workspaces/ada";
        var created = await ada.PostAsJsonAsync($"{root}/api-keys", new { name = "Script" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        using var valid = WithKey(factory, token);
        (await valid.GetAsync($"{root}/projects")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await valid.GetAsync($"{root}/api-keys")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await valid.PostAsJsonAsync($"{root}/projects", new { name = "Test" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await valid.PostAsJsonAsync("/api/hooks/email", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await valid.PostAsJsonAsync("/api/hooks/s/example", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var bad in new[] { "arxtic_key_wrong", "arxtic_pat_wrong", "unknown" })
        {
            using var invalid = WithKey(factory, bad);
            (await invalid.GetAsync($"{root}/projects")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await invalid.GetAsync($"{root}/api-keys")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task Other_credentials_reach_only_their_receivers()
    {
        await using var factory = new ArxticApiFactory();
        using var large = WithKey(factory, new string('a', 15000));
        (await large.GetAsync("/api/workspaces")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var mail = factory.CreateClient();
        mail.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "dXNlcjpwYXNz");
        (await mail.GetAsync("/api/workspaces")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The receiver gets this request and answers 404 because inbound email is disabled.
        (await mail.PostAsJsonAsync("/api/hooks/email", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
