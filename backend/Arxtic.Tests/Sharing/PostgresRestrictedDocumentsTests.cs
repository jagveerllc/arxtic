using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.LiveSections;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Sharing;

/// <summary>
/// What a restricted document (CONTRACTS C16.9) is left out of, on a real, freshly migrated database: every list of the
/// workspace that could name it, for a Member without a share, with one that only reads, and with one that edits; and
/// leaving the workspace, which takes the shares along. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresRestrictedDocumentsTests
{
    [PostgresFact]
    public async Task EveryList_LeavesItOut_UntilAShareGivesEnough()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var (owner, member, memberId) = await PeopleAsync(factory, database);
        var project = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Finance" }), HttpStatusCode.OK);
        var document = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Salaries" }), HttpStatusCode.Created);
        var source = await IdAsync(owner.PostAsJsonAsync($"/api/workspaces/acme/projects/{project}/sources",
            new { connectorType = "Manual", name = "Payroll", connectionConfig = """{"content":"Ada 100"}""" }), HttpStatusCode.OK);
        var group = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/groups", new { name = "Board" }), HttpStatusCode.Created);
        await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/group-shares", new { groupId = group, access = "View" }), HttpStatusCode.Created);
        await WaitingSectionAsync(factory, database, document, source);
        (await member.PutAsync($"/api/workspaces/acme/documents/{document}/star", null)).EnsureSuccessStatusCode();
        (await member.PostAsync($"/api/workspaces/acme/documents/{document}/visits", null)).EnsureSuccessStatusCode();

        string[] reading =
        [
            "documents", $"documents?projectId={project}", "documents/starred", "documents/recent", "search?q=salar", "search?q=payslip",
            $"groups/{group}", $"projects/{project}/sources/{source}"
        ];
        string[] editing = ["review", "needs-review", "health"];
        async Task<List<string>> NamingIt(HttpClient who)
        {
            var naming = new List<string>();
            foreach (var path in reading.Concat(editing))
                if ((await who.GetStringAsync($"/api/workspaces/acme/{path}")).Contains(document.ToString()))
                    naming.Add(path);
            return naming;
        }
        (await NamingIt(member)).Should().Equal(reading.Concat(editing), "nothing is restricted yet");

        await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/restricted", new { restricted = true }), HttpStatusCode.OK);
        (await NamingIt(member)).Should().BeEmpty();
        (await NamingIt(owner)).Should().BeEquivalentTo(reading.Concat(editing).Except(["documents/starred", "documents/recent"]));

        async Task ShareAsync(string access) =>
            await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/shares", new { userId = memberId, access }), HttpStatusCode.Created);
        await ShareAsync("Suggest");
        (await NamingIt(member)).Should().Equal(reading);
        await ShareAsync("Edit");
        (await NamingIt(member)).Should().Equal(reading.Concat(editing));
    }

    [PostgresFact]
    public async Task ALinkShare_CountsOnlyWhileItsLinkIsOn()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var (owner, member, _) = await PeopleAsync(factory, database);
        var project = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Finance" }), HttpStatusCode.OK);
        var document = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Salaries" }), HttpStatusCode.Created);
        await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/restricted", new { restricted = true }), HttpStatusCode.OK);
        async Task<int> Listed() => (await member.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents")).GetArrayLength();
        (await Listed()).Should().Be(0);

        var link = await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/link", new { access = "View" }), HttpStatusCode.OK);
        await JsonAsync(await member.PostAsync($"/api/links/{link.GetProperty("url").GetString()!.Split('/').Last()}/redeem", null), HttpStatusCode.OK);
        (await Listed()).Should().Be(1);
        await database.ExecuteAsync("UPDATE document_links SET expires_at = now() - interval '1 minute'");

        (await Listed()).Should().Be(0);
        (await member.GetAsync($"/api/workspaces/acme/documents/{document}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task LeavingTheWorkspace_TakesTheSharesAndTheGroupsAlong()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database);
        var (owner, _, memberId) = await PeopleAsync(factory, database);
        var project = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Finance" }), HttpStatusCode.OK);
        var document = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Salaries" }), HttpStatusCode.Created);
        await JsonAsync(await owner.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/restricted", new { restricted = true }), HttpStatusCode.OK);
        await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/shares", new { userId = memberId, access = "Edit" }), HttpStatusCode.Created);
        var group = await IdAsync(owner.PostAsJsonAsync("/api/workspaces/acme/groups", new { name = "Board" }), HttpStatusCode.Created);
        await JsonAsync(await owner.PutAsync($"/api/workspaces/acme/groups/{group}/members/{memberId}", null), HttpStatusCode.OK);
        await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/group-shares", new { groupId = group, access = "View" }), HttpStatusCode.Created);
        (await database.ScalarAsync("SELECT count(*) FROM document_shares")).Should().Be(2);

        var gone = factory.SignedIn("user|max", "Max");
        (await gone.GetAsync($"/api/shared/documents/{document}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await database.ScalarAsync("SELECT count(*) FROM document_shares")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM share_group_members")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM document_group_shares")).Should().Be(1, "the group keeps its share");
    }

    /// <summary>Olivia, who owns Acme, and Max, a Member.</summary>
    private static async Task<(HttpClient Owner, HttpClient Member, Guid MemberId)> PeopleAsync(ArxticApiFactory factory, TemporaryDatabase database)
    {
        var owner = factory.SignedIn("user|olivia", "Olivia", TestWorkspaces.TeamEntry());
        var member = factory.SignedIn("user|max", "Max", TestWorkspaces.TeamEntry(role: "member"));
        foreach (var client in new[] { owner, member })
            (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        return (owner, member, Guid.Parse((await database.TextAsync("""SELECT "Id"::text FROM "Users" WHERE "Sub" = 'user|max'"""))!));
    }

    /// <summary>A section of the document that reads the source and has never been filled, and a suggestion that waits.</summary>
    private static async Task WaitingSectionAsync(ArxticApiFactory factory, TemporaryDatabase database, Guid document, Guid source)
    {
        var workspace = Guid.Parse((await database.TextAsync($"SELECT workspace_id::text FROM documents WHERE id = '{document}'"))!);
        var creator = Guid.Parse((await database.TextAsync($"SELECT created_by_user_id::text FROM documents WHERE id = '{document}'"))!);
        var section = new LiveSection(document, workspace, "Numbers", "", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange("UTC"), AddPosition.Top, creator, DateTime.UtcNow, DateTime.UtcNow);
        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, source)], DateTime.UtcNow);
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), workspace, document, section.Id, Guid.NewGuid(), "Numbers", "Ada earns more.",
            [new SuggestionEditDraft("b0", "replace", "Ada 110", SuggestionEditVerdict.Ok, [], [])], DateTime.UtcNow);
        suggestion.RecordPatch([0], direct: false, [0], new Dictionary<int, string>(), ["b0"], DateTime.UtcNow);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>();
        db.Sections.Add(section);
        db.Suggestions.Add(suggestion);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> IdAsync(Task<HttpResponseMessage> response, HttpStatusCode expected) =>
        (await JsonAsync(await response, expected)).GetProperty("id").GetGuid();

    /// <summary>The API on the database, with a collab service that stores a projection of its own for each new document.</summary>
    private static ArxticApiFactory Factory(TemporaryDatabase database) =>
        new(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["App:SigningSecret"] = TestCredentials.Secret
            },
            services => services.AddSingleton<ICollabClient>(new FakeCollabClient
            {
                OnCreate = (id, projection) => database.ExecuteAsync($$"""
                    INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
                    VALUES ('{{id}}', 'hash', '{{JsonSerializer.Serialize(projection, new JsonSerializerOptions(JsonSerializerDefaults.Web))}}', 'payslip', 'payslip',
                            to_tsvector('simple', 'payslip'), ARRAY[]::uuid[], 1, now());
                    """)
            }),
            inMemoryUsers: false);
}
