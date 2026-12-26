using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Tests.TestSupport;
using FluentAssertions;

namespace Arxtic.Tests.Api;

/// <summary>
/// The API on a real, freshly migrated database in the default setup (AI off).
/// Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public class PostgresApiTests
{
    [PostgresFact]
    public async Task DefaultSetup_WorkspacesFromAccountsAndProjectsWork_WithoutLimits()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            inMemoryUsers: false);
        var client = factory.SignedIn("user|ada", "Ada", TestWorkspaces.PersonalEntry("ada"), TestWorkspaces.TeamEntry("platform-team"));

        var workspaces = await client.GetFromJsonAsync<JsonElement>("/api/workspaces");
        workspaces.EnumerateArray().Select(w => (w.GetProperty("slug").GetString(), w.GetProperty("kind").GetString(), w.GetProperty("role").GetString()))
            .Should().Equal(("ada", "Personal", "Owner"), ("platform-team", "Team", "Owner"));
        var entitlements = workspaces[0].GetProperty("entitlements");
        entitlements.GetProperty("features").EnumerateArray().Select(f => f.GetString()).Should().Equal("agents", "ai", "public_pages", "source_hooks");
        entitlements.GetProperty("included").GetBoolean().Should().BeTrue();

        for (var i = 0; i < 3; i++)
            (await client.PostAsJsonAsync("/api/workspaces/ada/projects", new { name = $"Project {i}" }))
                .StatusCode.Should().Be(HttpStatusCode.OK, "the plan has no project limit");

        (await client.PostAsJsonAsync("/api/workspaces/platform-team/projects", new { name = "Team project" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonElement>("/api/workspaces/platform-team/projects")).GetArrayLength().Should().Be(1);
        (await client.GetFromJsonAsync<JsonElement>("/api/workspaces/ada/projects")).GetArrayLength().Should().Be(3);

        (await client.GetAsync("/api/workspaces/nobody-here/projects")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task ThePlansLimits_Answer402LimitReached_WithTheUpgradeLink()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            inMemoryUsers: false);
        var client = factory.SignedIn("user|ada", "Ada", TestWorkspaces.PersonalEntry("ada", TestWorkspaces.Limited("projects", 1)));

        (await client.PostAsJsonAsync("/api/workspaces/ada/projects", new { name = "One" })).EnsureSuccessStatusCode();
        var refused = await client.PostAsJsonAsync("/api/workspaces/ada/projects", new { name = "Two" });

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        refused.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("limit-reached");
        problem.GetProperty("limit").GetString().Should().Be("projects");
        problem.GetProperty("max").GetInt32().Should().Be(1);
        problem.GetProperty("links").GetProperty("upgrade").GetString().Should().StartWith(FakeAccounts.Url);
        problem.GetProperty("detail").GetString().Should().Contain("limit of 1");

        var workspaces = await client.GetFromJsonAsync<JsonElement>("/api/workspaces");
        workspaces[0].GetProperty("entitlements").GetProperty("limits").GetProperty("projects").GetInt32().Should().Be(1);
    }
}
