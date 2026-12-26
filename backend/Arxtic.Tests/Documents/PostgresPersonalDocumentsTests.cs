using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Starred and recent documents (CONTRACTS C12.1) and a duplicate (C12) on a freshly migrated database, the collab
/// service faked by a client that writes the rows the real one would. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresPersonalDocumentsTests
{
    [PostgresFact]
    public async Task StarsAndVisits_AreKeptPerPerson_Pruned_AndGoWithTheirDocument()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(alice, "acme", "Roadmap");
        var brief = await CreateDocumentAsync(alice, project, "Brief");
        var plan = await CreateDocumentAsync(alice, project, "Plan");

        var first = await (await alice.PutAsync(Url(brief, "/star"), null)).Content.ReadFromJsonAsync<JsonElement>();
        (await alice.PutAsync(Url(plan, "/star"), null)).EnsureSuccessStatusCode();
        var again = await (await alice.PutAsync(Url(brief, "/star"), null)).Content.ReadFromJsonAsync<JsonElement>();
        again.GetProperty("starredAt").GetDateTime().Should().Be(first.GetProperty("starredAt").GetDateTime());
        (await database.ScalarAsync("SELECT count(*) FROM document_stars")).Should().Be(2);
        Ids(await alice.GetFromJsonAsync<JsonElement>(Url(suffix: "/starred"))).Should().Equal(plan, brief);

        (await alice.PostAsync(Url(plan, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await alice.PostAsync(Url(brief, "/visits"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Ids(await alice.GetFromJsonAsync<JsonElement>(Url(suffix: "/recent"))).Should().Equal(brief, plan);
        // A visit never moves back (an older request arriving late).
        await database.ExecuteAsync($"UPDATE document_visits SET visited_at = now() + interval '1 hour' WHERE document_id = '{plan}'");
        (await alice.PostAsync(Url(plan, "/visits"), null)).EnsureSuccessStatusCode();
        (await database.TextAsync($"SELECT visited_at > now() + interval '30 minutes' FROM document_visits WHERE document_id = '{plan}'"))
            .Should().Be("True");

        // Deleted for good: its star and visit go with it.
        (await alice.DeleteAsync(Url(plan))).EnsureSuccessStatusCode();
        (await alice.DeleteAsync(Url(plan, "?permanent=true"))).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM document_stars WHERE document_id = '{plan}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM document_visits WHERE document_id = '{plan}'")).Should().Be(0);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var personal = scope.ServiceProvider.GetRequiredService<IPersonalDocumentRepository>();
            var userId = Guid.Parse((await database.TextAsync("SELECT DISTINCT user_id FROM document_stars"))!);
            (await personal.DeleteForUserAsync(userId)).Should().Be(2, "a star and a visit");
        }
        (await database.ScalarAsync("SELECT count(*) FROM document_stars")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM document_visits")).Should().Be(0);
    }

    [PostgresFact]
    public async Task OnlyTheLatestHundredVisits_AreKept()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(alice, "acme", "Roadmap");
        var latest = await CreateDocumentAsync(alice, project, "Latest");
        (await alice.PostAsync(Url(latest, "/visits"), null)).EnsureSuccessStatusCode();
        // 120 older documents, each visited a second apart, written as the API would.
        await database.ExecuteAsync("""
            WITH made AS (
                INSERT INTO documents
                SELECT (jsonb_populate_record(NULL::documents, to_jsonb(d) || jsonb_build_object('id', gen_random_uuid()))).*
                FROM documents d, generate_series(1, 120)
                RETURNING id, workspace_id)
            INSERT INTO document_visits (user_id, document_id, workspace_id, visited_at)
            SELECT v.user_id, made.id, made.workspace_id, now() - interval '1 day' - random() * interval '1 hour'
            FROM made, (SELECT DISTINCT user_id FROM document_visits) v
            """);
        (await database.ScalarAsync("SELECT count(*) FROM document_visits")).Should().Be(121);

        (await alice.PostAsync(Url(latest, "/visits"), null)).EnsureSuccessStatusCode();

        (await database.ScalarAsync("SELECT count(*) FROM document_visits")).Should().Be(DocumentVisit.KeptPerWorkspace);
        (await database.ScalarAsync($"SELECT count(*) FROM document_visits WHERE document_id = '{latest}'")).Should().Be(1);
        Ids(await alice.GetFromJsonAsync<JsonElement>(Url(suffix: "/recent?limit=50")))[0].Should().Be(latest);
    }

    [PostgresFact]
    public async Task ADuplicate_IsADocumentOfItsOwn()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(alice, "acme", "Roadmap");
        var brief = await CreateDocumentAsync(alice, project, "Brief");

        var response = await alice.PostAsJsonAsync(Url(brief, "/duplicate"), new { });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var copy = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await database.TextAsync($"SELECT title FROM documents WHERE id = '{copy}'")).Should().Be("Copy of Brief");
        (await database.ScalarAsync("SELECT count(*) FROM document_states")).Should().Be(2);
    }

    private static string Url(Guid? id = null, string suffix = "") =>
        "/api/workspaces/acme/documents" + (id is null ? "" : $"/{id}") + suffix;

    private static List<Guid> Ids(JsonElement list) => list.EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToList();

    private static FakeCollabClient SqlWritingCollab(TemporaryDatabase database) => new()
    {
        OnCreate = (id, projection) => database.ExecuteAsync($$"""
            INSERT INTO document_states (document_id, state, updated_at) VALUES ('{{id}}', '\x00', now());
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{{id}}', 'hash', '{{JsonSerializer.Serialize(projection, new JsonSerializerOptions(JsonSerializerDefaults.Web))}}', 'm', 'p',
                    to_tsvector('simple', 'p'), ARRAY[]::uuid[], {{projection.WordCount}}, now());
            """)
    };

    private static ArxticApiFactory Factory(TemporaryDatabase database, ICollabClient collab) =>
        new(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            services =>
            {
                services.AddSingleton(collab);
            },
            inMemoryUsers: false);

    private static async Task<Guid> CreateProjectAsync(HttpClient client, string slug, string name) =>
        (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name })).Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("id").GetGuid();

    private static async Task<Guid> CreateDocumentAsync(HttpClient client, Guid project, string title)
    {
        var response = await client.PostAsJsonAsync(Url(), new { projectId = project, title });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        await Task.Delay(5);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }
}
