using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Worker;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Arxtic.Tests.Sharing.SharingHarness;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// Transclusion on a real, freshly migrated database (CONTRACTS C42.4, C42.6): <c>section_embeds</c> and its cascade,
/// the sweep reading <c>document_projections.embeds</c> past its cursor in <c>sweep_cursors</c>, the picker's SQL
/// (titles, the trash, detached sections, a wildcard that is only text), <c>embedded-in</c>, and the embed route reading
/// B's stored projection. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresEmbedTests
{
    [PostgresFact]
    public async Task TheSweep_ThePicker_EmbeddedIn_AndTheRoute_OnARealDatabase()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient();
        await using var factory = Factory(database, collab);
        var owner = factory.SignedIn("user|olivia", "Olivia", TestWorkspaces.TeamEntry());
        var project = (await JsonAsync(await owner.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" }), HttpStatusCode.OK))
            .GetProperty("id").GetGuid();
        var source = await DocumentAsync(owner, project, "Pricing source");
        var host = await DocumentAsync(owner, project, "Competitor brief");
        var memo = await DocumentAsync(owner, project, "Board memo");
        var section = (await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{source}/sections",
            new { title = "Plans_100%", placement = new { clientInserted = true } }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var detached = (await JsonAsync(await owner.PostAsJsonAsync($"/api/workspaces/acme/documents/{source}/sections",
            new { title = "Old plans", placement = new { clientInserted = true } }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await database.ExecuteAsync($"UPDATE live_sections SET status = 'Detached', detached_at = now() WHERE id = '{detached}'");

        await database.ExecuteAsync(ProjectionSql(source, "a-1", "1 minute"));
        await database.ExecuteAsync(ProjectionSql(host, "b-1", "1 minute", section));
        await database.ExecuteAsync(ProjectionSql(memo, "m-1", "1 minute", section, section, Guid.NewGuid()));
        collab.SeedSection(source, section, "Starter is $15 a month.");

        await SweepAsync(factory);
        (await database.ScalarAsync($"SELECT count(*) FROM section_embeds WHERE section_id = '{section}' AND source_document_id = '{source}'"))
            .Should().Be(3, "B's one embed and the memo's two, each with A as its document");
        (await database.ScalarAsync("SELECT count(*) FROM section_embeds WHERE source_document_id IS NULL")).Should().Be(1, "the forged one");
        (await database.TextAsync("SELECT name FROM sweep_cursors WHERE name = 'section-embeds'")).Should().Be(EmbedSweep.CursorName);

        // The picker: by the section's title (its _ and % are text) or the document's, the host's own left out.
        var picked = await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections?q=s_100%25&exclude={host}");
        picked.EnumerateArray().Select(s => (s.GetProperty("sectionId").GetGuid(), s.GetProperty("embeddedIn").GetInt32()))
            .Should().Equal([(section, 2)], "the hosts, each once; never the detached section");
        (await owner.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/sections?q=pricing")).GetArrayLength().Should().Be(1);
        (await owner.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/sections?q=n%251")).GetArrayLength().Should().Be(0, "% is only text");
        (await owner.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/sections?q=Plan_")).GetArrayLength().Should().Be(0, "_ is only text");
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections?exclude={source}")).GetArrayLength().Should().Be(0);

        var hosts = await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{section}/embedded-in");
        hosts.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("title").GetString()).Should().Equal("Board memo", "Competitor brief");

        var embed = await JsonAsync(await owner.GetAsync($"/api/workspaces/acme/documents/{host}/embeds/{section}"), HttpStatusCode.OK);
        (embed.GetProperty("status").GetString(), embed.GetProperty("title").GetString()).Should().Be(("ok", "Plans_100%"));
        (await owner.GetAsync($"/api/workspaces/acme/documents/{host}/embeds/{detached}")).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "B's stored projection doesn't embed it");

        // The memo goes to the trash: no longer a host. The section is deleted: members are told it was removed.
        (await owner.DeleteAsync($"/api/workspaces/acme/documents/{memo}")).EnsureSuccessStatusCode();
        (await owner.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{section}/embedded-in")).GetProperty("documents")
            .GetArrayLength().Should().Be(1);
        (await owner.DeleteAsync($"/api/workspaces/acme/sections/{section}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var removed = await JsonAsync(await owner.GetAsync($"/api/workspaces/acme/documents/{host}/embeds/{section}"), HttpStatusCode.OK);
        (removed.GetProperty("status").GetString(), removed.GetProperty("reason").GetString()).Should().Be(("unavailable", "section-removed"));

        // The embed's block gets a new ID (cut and pasted): the section's document is remembered for the section, not the block.
        await database.ExecuteAsync($"DELETE FROM document_projections WHERE document_id = '{host}'");
        await database.ExecuteAsync(ProjectionSql(host, "b-1b", "30 seconds", "pasted-", section));
        await SweepAsync(factory);
        (await database.TextAsync($"SELECT block_id FROM section_embeds WHERE document_id = '{host}'")).Should().Be("pasted-0");
        var stillRemoved = await JsonAsync(await owner.GetAsync($"/api/workspaces/acme/documents/{host}/embeds/{section}"), HttpStatusCode.OK);
        stillRemoved.GetProperty("reason").GetString().Should().Be("section-removed");

        // B drops the embed: the next sweep removes its row. A document deleted for good takes its rows with it.
        await database.ExecuteAsync($"DELETE FROM document_projections WHERE document_id = '{host}'");
        await database.ExecuteAsync(ProjectionSql(host, "b-2", "20 seconds"));
        await SweepAsync(factory);
        (await database.ScalarAsync($"SELECT count(*) FROM section_embeds WHERE document_id = '{host}'")).Should().Be(0);
        await database.ExecuteAsync($"DELETE FROM documents WHERE id = '{memo}'");
        (await database.ScalarAsync("SELECT count(*) FROM section_embeds")).Should().Be(0, "the cascade");
    }

    internal static async Task SweepAsync(ArxticApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<EmbedSweep>().Single().SweepAsync(CancellationToken.None);
    }

    internal static async Task<Guid> DocumentAsync(HttpClient owner, Guid project, string title) =>
        (await JsonAsync(await owner.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title }), HttpStatusCode.Created))
        .GetProperty("id").GetGuid();

    /// <summary>A stored projection embedding the sections (blocks e0, e1…), stored <paramref name="age"/> ago.</summary>
    private static string ProjectionSql(Guid document, string stateHash, string age, params Guid[] embedded) =>
        ProjectionSql(document, stateHash, age, "e", embedded);

    /// <summary>The same, with the embeds' blocks named <paramref name="blockPrefix"/>0, 1….</summary>
    private static string ProjectionSql(Guid document, string stateHash, string age, string blockPrefix, params Guid[] embedded)
    {
        var embeds = string.Join(",", embedded.Select((id, i) => $$"""{"block":"{{blockPrefix}}{{i}}","sectionId":"{{id}}"}"""));
        var blocks = string.Join(",", embedded.Select((id, i) =>
            $$"""{"id":"{{blockPrefix}}{{i}}","type":"sectionEmbed","sectionId":null,"text":"","markdown":"<!-- arxtic:embed {{id}} -->","hash":"h{{i}}","pendingSuggestionIds":[],"embedSectionId":"{{id}}"}"""));
        return $"""
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{document}', '{stateHash}', '{"{"}"v":1,"stateHash":"{stateHash}","blocks":[{blocks}],"embeds":[{embeds}]{"}"}', '', '',
                    to_tsvector('simple', ''), '{"{}"}', 0, now() - interval '{age}')
            """;
    }

    internal static ArxticApiFactory Factory(TemporaryDatabase database, FakeCollabClient collab) =>
        new(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["Collab:TokenSecret"] = TokenSecret
            },
            services => services.AddSingleton<ICollabClient>(collab),
            inMemoryUsers: false);
}
