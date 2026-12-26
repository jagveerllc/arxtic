using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// A sign-in after a membership ended or a role went below edit ends the person's open editing in that workspace, once it
/// is saved. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class SignInRevocationTests
{
    private static readonly string Personal = TestWorkspaces.PersonalEntry("ada");

    private static string Team(string role) => TestWorkspaces.TeamEntry("acme", role);

    [PostgresFact]
    public async Task ASignIn_RevokesWhenAccessOrEditRightsGo()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(collab);
            },
            inMemoryUsers: false);
        var issued = DateTime.UtcNow.AddMinutes(-4);

        async Task SignInAsync(string claim)
        {
            issued = issued.AddSeconds(10);
            var client = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", $"[{claim}]", issued, name: "Ada"));
            (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        }

        await SignInAsync($"{Personal},{Team("member")}");
        var userId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|ada'");
        var acme = await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'");
        collab.Calls.Should().BeEmpty("joining takes nothing away");

        await SignInAsync($"{Personal},{Team("admin")}");
        collab.Calls.Should().BeEmpty("Member to Admin keeps edit rights");

        await SignInAsync($"{Personal},{Team("viewer")}");
        collab.Calls.Should().Equal($"disconnect-user {acme} {userId}");

        await SignInAsync(Personal);
        collab.Calls.Should().Equal($"disconnect-user {acme} {userId}", $"disconnect-user {acme} {userId}");
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{acme}'")).Should().Be(0);

        // A collab failure doesn't fail the sign-in.
        await SignInAsync($"{Personal},{Team("member")}");
        collab.Failure = new CollabUnavailableException("down");
        await SignInAsync(Personal);
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{acme}'")).Should().Be(0);
    }

    /// <summary>The person's own request, which saves the sign-in, waits about the revocation timeout, not 30 s.</summary>
    [PostgresFact]
    public async Task ASignIn_CompletesWhileCollabHangs()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new HangingCollabClient();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(collab);
            },
            inMemoryUsers: false);
        var second = TestWorkspaces.TeamEntry("beta", "member");
        var issued = DateTime.UtcNow.AddMinutes(-4);
        (await OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", $"[{Personal},{Team("member")},{second}]", issued))
            .GetAsync("/api/workspaces")).EnsureSuccessStatusCode();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var response = await OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", $"[{Personal}]", issued.AddSeconds(10)))
            .GetAsync("/api/workspaces");
        clock.Stop();

        response.EnsureSuccessStatusCode();
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength().Should().Be(1);
        collab.Started.Should().Be(2, "both teams were dropped");
        clock.Elapsed.Should().BeLessThan(CollabRevocations.DefaultTimeout + TimeSpan.FromSeconds(3),
            "the two revocations run together, each within the timeout");
    }
}
