using System.Net;
using System.Net.Http.Headers;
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
/// Versions, files and search on a real, freshly migrated database (auth none), the collab service faked by a
/// client that writes the rows the real one would. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresDocumentContentTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    [PostgresFact]
    public async Task Versions_AreReadFromTheTable_AndNamedAndRestoredThroughTheCollabService()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = Collab(database);
        await using var factory = Factory(database, collab);
        var (client, slug, project) = await SetUpAsync(factory);

        var id = await CreateAsync(client, slug, project, "Pricing brief");
        var versions = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents/{id}/versions");
        var created = versions.EnumerateArray().Should().ContainSingle().Subject;
        created.GetProperty("reason").GetString().Should().Be("Created");
        created.GetProperty("editors")[0].GetProperty("name").GetString().Should().Be("Alice");
        var createdId = created.GetProperty("id").GetGuid();

        var named = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents/{id}/versions", new { name = "Before launch" });
        named.StatusCode.Should().Be(HttpStatusCode.Created);
        (await named.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("number").GetInt32().Should().Be(2);
        var restored = await client.PostAsync($"/api/workspaces/{slug}/documents/{id}/versions/{createdId}/restore", null);
        (await restored.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString().Should().Be("Restore");

        var all = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents/{id}/versions");
        all.EnumerateArray().Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("reason").GetString()))
            .Should().Equal((3, "Restore"), (2, "Named"), (1, "Created"));
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents/{id}/versions/{createdId}");
        detail.GetProperty("content").GetProperty("type").GetString().Should().Be("doc");
        detail.GetProperty("markdown").GetString().Should().Be("m");
        (await client.GetAsync($"/api/workspaces/{slug}/documents/{id}/versions/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task Files_AreStoredInTheRow_Served_AndDeletedWithTheirDocument()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var id = await CreateAsync(client, slug, project, "Chart");

        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(file, "file", "chart.png");
        form.Add(new StringContent(id.ToString()), "documentId");
        var uploaded = await client.PostAsync($"/api/workspaces/{slug}/files", form);
        uploaded.StatusCode.Should().Be(HttpStatusCode.Created);
        var url = (await uploaded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();

        (await database.ScalarAsync($"SELECT octet_length(bytes) FROM document_files WHERE document_id = '{id}' AND storage_key IS NULL")).Should().Be(Png.Length);
        (await (await client.GetAsync(url)).Content.ReadAsByteArrayAsync()).Should().Equal(Png);

        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{id}")).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{id}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync("SELECT count(*) FROM document_files")).Should().Be(0);
        (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task Search_WeightsTitles_MatchesPrefixes_AndKeepsToTheWorkspace()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var otherProject = await CreateProjectAsync(client, slug, "Other project");

        var titled = await CreateAsync(client, slug, project, "Pricing brief");
        var mentioned = await CreateAsync(client, slug, project, "Release notes");
        var elsewhere = await CreateAsync(client, slug, otherProject, "Roadmap");
        var trashed = await CreateAsync(client, slug, project, "Old pricing");
        var untouched = await CreateAsync(client, slug, project, "Hiring plan");
        await SetTextAsync(database, titled, "Starter costs $12 a month.");
        await SetTextAsync(database, mentioned, "We changed the Starter \"pricing\" & the Pro tier <b>again</b>.");
        await SetTextAsync(database, elsewhere, "Pricing work moves to Q3.");
        await SetTextAsync(database, trashed, "pricing pricing pricing");
        await SetTextAsync(database, untouched, "Nothing relevant here.");
        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{trashed}")).EnsureSuccessStatusCode();

        // Another workspace's document with the same words never shows.
        var foreign = Guid.NewGuid();
        await database.ExecuteAsync($"""
            INSERT INTO documents (id, workspace_id, project_id, title, created_by_user_id, created_at, updated_at)
            VALUES ('{foreign}', gen_random_uuid(), gen_random_uuid(), 'Pricing secrets', gen_random_uuid(), now(), now());
            """);
        await SetTextAsync(database, foreign, "pricing pricing");

        async Task<List<JsonElement>> Search(string q, Guid? projectId = null) =>
            (await client.GetFromJsonAsync<JsonElement>(
                $"/api/workspaces/{slug}/search?q={Uri.EscapeDataString(q)}" + (projectId is null ? "" : $"&projectId={projectId}")))
            .GetProperty("hits").EnumerateArray().ToList();

        var hits = await Search("pricing");
        hits.Select(h => h.GetProperty("documentId").GetGuid()).Should().Equal([titled, elsewhere, mentioned], "a title match ranks first");
        var snippet = hits.Single(h => h.GetProperty("documentId").GetGuid() == mentioned).GetProperty("snippetHtml").GetString();
        snippet.Should().Contain("&quot;<mark>pricing</mark>&quot;").And.Contain("&amp;").And.NotContain("<b>");
        hits[0].GetProperty("projectId").GetGuid().Should().Be(project);
        hits[0].GetProperty("title").GetString().Should().Be("Pricing brief");

        (await Search("pric")).Select(h => h.GetProperty("documentId").GetGuid()).Should().BeEquivalentTo([titled, elsewhere, mentioned]);
        (await Search("starter pric")).Select(h => h.GetProperty("documentId").GetGuid()).Should().BeEquivalentTo([titled, mentioned]);
        (await Search("pricing", otherProject)).Select(h => h.GetProperty("documentId").GetGuid()).Should().Equal(elsewhere);
        (await Search("hiring")).Single().GetProperty("snippetHtml").GetString().Should().NotContain("<mark>", "a title-only match");
        (await Search("'); DROP TABLE documents; --")).Should().BeEmpty();
        (await database.ScalarAsync("SELECT count(*) FROM documents")).Should().Be(6, "nothing was dropped");
    }

    [PostgresFact]
    public async Task ASearchThatFindsNothing_LooksForTheWordsSpelledMostLikeIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var onboarding = await CreateAsync(client, slug, project, "Onboarding checklist");
        var prices = await CreateAsync(client, slug, project, "Prices 2025");
        var trashed = await CreateAsync(client, slug, project, "Quarterly invoicing");
        await SetTextAsync(database, onboarding, "Laptop, badge and accounts on day one.");
        await SetTextAsync(database, prices, "The Starter plan costs 12 dollars.");
        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{trashed}")).EnsureSuccessStatusCode();

        async Task<(string? Corrected, List<Guid> Hits)> Search(string q)
        {
            var found = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/search?q={Uri.EscapeDataString(q)}");
            return (found.GetProperty("corrected").GetString(), found.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("documentId").GetGuid()).ToList());
        }

        (await Search("onboarding")).Should().BeEquivalentTo(((string?)null, new List<Guid> { onboarding }));
        (await Search("Onbaording laptop")).Should().BeEquivalentTo(("onboarding laptop", new List<Guid> { onboarding }), "two letters changed places");
        (await Search("badg3")).Hits.Should().BeEmpty("a word with a digit is a name or a number, not a typo");
        (await Search("prices 2024")).Hits.Should().BeEmpty("another year is another thing");
        (await Search("plam")).Should().BeEquivalentTo(("plan", new List<Guid> { prices }));
        (await Search("plxm")).Hits.Should().BeEmpty("two of four letters are too many");
        (await Search("laptop starter")).Should().BeEquivalentTo(((string?)null, new List<Guid>()), "both words are there, only not in one document");
        (await Search("invoicng")).Hits.Should().BeEmpty("the words of a document in the trash aren't offered");
    }

    [PostgresFact]
    public async Task ASearch_CanBeNarrowedToAPerson_ATimeAndWaitingChanges()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var mine = await CreateAsync(client, slug, project, "Pricing brief");
        var theirs = await CreateAsync(client, slug, project, "Pricing history");
        var other = Guid.NewGuid();
        await database.ExecuteAsync($"""
            UPDATE documents SET last_edited_by_user_id = '{other}', last_edited_at = now() - interval '40 days' WHERE id = '{theirs}';
            INSERT INTO suggestions (id, workspace_id, document_id, author_kind, author_name, summary, status, blocks, accepted_blocks, rejected_blocks, direct, created_at)
            SELECT gen_random_uuid(), workspace_id, id, 'Agent', 'Agent', '', 'Pending', '["b1"]', '[]', '[]', false, now() FROM documents WHERE id = '{theirs}';
            """);

        async Task<List<Guid>> Search(string filter) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/search?q=pricing{filter}"))
            .GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("documentId").GetGuid()).ToList();

        (await Search("")).Should().BeEquivalentTo([mine, theirs]);
        (await Search($"&editedBy={other}")).Should().Equal(theirs);
        (await Search($"&editedAfter={DateTime.UtcNow.AddDays(-30):yyyy-MM-dd}")).Should().Equal(mine);
        (await Search("&waiting=true")).Should().Equal(theirs);
        (await Search($"&waiting=true&editedAfter={DateTime.UtcNow.AddDays(-30):O}")).Should().BeEmpty();
    }

    /// <summary>
    /// The collab service records applied changes in <c>document_applied_changes</c>; the rows need their document and
    /// go with it.
    /// </summary>
    [PostgresFact]
    public async Task OldVersions_ArePruned_KeepingTheLatestAndNamedOnes_AndNumberingGoesOn()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = Collab(database);
        await using var factory = Factory(database, collab);
        var (client, slug, project) = await SetUpAsync(factory);
        var id = await CreateAsync(client, slug, project, "Busy");
        var other = await CreateAsync(client, slug, project, "Quiet");
        await database.ExecuteAsync($$"""
            INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, name, editor_user_ids, created_at)
            SELECT gen_random_uuid(), '{{id}}', n, '\x00', '{"type":"doc"}', 'm', 'Auto', CASE WHEN n = 2 THEN 'Launch' END, '{}',
                   now() - interval '100 days'
            FROM generate_series(2, 6) AS n;
            UPDATE document_versions SET created_at = now() - interval '100 days';
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var versions = scope.ServiceProvider.GetRequiredService<IDocumentVersionRepository>();
            (await versions.PruneAsync(DateTime.UtcNow.AddDays(-30), keepLatest: 2)).Should().Be(3, "1, 3 and 4 of Busy");
        }

        var left = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents/{id}/versions");
        left.EnumerateArray().Select(v => v.GetProperty("number").GetInt32()).Should().Equal(6, 5, 2);
        (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents/{other}/versions")).GetArrayLength()
            .Should().Be(1, "a document's latest are kept however old");
        var named = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents/{id}/versions", new { name = "After" });
        (await named.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("number").GetInt32().Should().Be(7);
    }

    [PostgresFact]
    public async Task AppliedChanges_NeedTheirDocument_AndGoWithIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var id = await CreateAsync(client, slug, project, "Patched");
        var suggestion = Guid.NewGuid();

        await database.ExecuteAsync($"""
            INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at)
            VALUES ('{id}', '{id}', 'Create', NULL, now()), ('{id}', '{suggestion}', 'Patch', 'suggest', now());
            """);
        await FluentActions.Invoking(() => database.ExecuteAsync($"""
                INSERT INTO document_applied_changes (document_id, change_id, kind, mode, applied_at)
                VALUES ('{id}', '{suggestion}', 'Patch', 'direct', now());
                """))
            .Should().ThrowAsync<Npgsql.PostgresException>("(document, change, kind) is the key");
        await FluentActions.Invoking(() => database.ExecuteAsync($"""
                INSERT INTO document_applied_changes (document_id, change_id, kind, applied_at)
                VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', 'Patch', now());
                """))
            .Should().ThrowAsync<Npgsql.PostgresException>("a change needs its document");

        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{id}")).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{id}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync("SELECT count(*) FROM document_applied_changes")).Should().Be(0, "they go with the document");
    }

    /// <summary>A stored projection with IDs that aren't UUIDs still reads, without those entries.</summary>
    [PostgresFact]
    public async Task AStoredProjectionWithBadIds_StillReads()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var id = await CreateAsync(client, slug, project, "Old document");
        await database.ExecuteAsync($$"""
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{{id}}', 'h', '{{ProjectionTests.BadIds.Replace("'", "''")}}', 'm', 'old text', to_tsvector('simple', 'old text'), '{}', 3, now());
            """);

        await using var scope = factory.Services.CreateAsyncScope();
        var projection = await scope.ServiceProvider.GetRequiredService<Arxtic.Domain.Documents.IDocumentRepository>().GetProjectionAsync(id);

        projection!.Sections.Should().ContainSingle();
        projection.Skipped.Should().HaveCount(8);
        (await client.GetAsync($"/api/workspaces/{slug}/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/workspaces/{slug}/documents")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/search?q=old")).GetProperty("hits").GetArrayLength().Should().Be(1);
    }

    /// <summary>Long names with an emoji at the cut are stored as valid text: uploads and an import's title.</summary>
    [PostgresFact]
    public async Task LongNamesWithAnEmojiAtTheCut_AreStored()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var stem = new string('x', 195);

        async Task<JsonElement> UploadAsync(string name, string type, byte[] content)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
            form.Add(file, "file", name);
            var response = await client.PostAsync($"/api/workspaces/{slug}/files", form);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        (await UploadAsync(stem + "\U0001F600zzzz.png", "image/png", Png)).GetProperty("name").GetString().Should().Be(stem + ".png");
        (await UploadAsync(stem + "\U0001F600zz.sh", "text/plain", "echo hi"u8.ToArray())).GetProperty("name").GetString().Should().Be(stem + ".txt");

        var importForm = new MultipartFormDataContent();
        var markdown = new ByteArrayContent("# Hi"u8.ToArray());
        markdown.Headers.ContentType = MediaTypeHeaderValue.Parse("text/markdown");
        importForm.Add(markdown, "file", new string('t', 195) + "\U0001F600 notes.md");
        importForm.Add(new StringContent(project.ToString()), "projectId");
        var imported = await client.PostAsync($"/api/workspaces/{slug}/documents/import", importForm);
        imported.StatusCode.Should().Be(HttpStatusCode.Created);
        var title = (await imported.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString();
        Arxtic.Tests.Files.FileTypesTests.IsValidUtf16(title!).Should().BeTrue();
        (await database.ScalarAsync("SELECT count(*) FROM document_files")).Should().Be(2);
    }

    /// <summary>Terms are tokenized by PostgreSQL exactly as the documents were, whatever their script or punctuation.</summary>
    [PostgresFact]
    public async Task Search_FindsVersionsFileNamesAddressesAndEveryScript()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, Collab(database));
        var (client, slug, project) = await SetUpAsync(factory);
        var texts = new Dictionary<string, string>
        {
            ["release"] = "Release v0.3.0 is 3.5 times faster; details in report.pdf at example.com, or mail foo@x.com.",
            ["hindi"] = "मैं हिन्दी बोलता हूँ",
            ["thai"] = "ภาษาไทยง่ายมาก",
            ["arabic"] = "مَرْحَبًا بالعالم",
            ["french"] = "Le café est fermé",
            ["plain"] = "a b c",
            // The vector is built as the collab service builds it, < and > made spaces.
            ["tags"] = "Use the <marquee> element, or kk<mm>nn"
        };
        var ids = new Dictionary<string, Guid>();
        foreach (var (name, text) in texts)
        {
            ids[name] = await CreateAsync(client, slug, project, name);
            await SetTextAsync(database, ids[name], text);
        }

        async Task<List<Guid>> Search(string q) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/search?q={Uri.EscapeDataString(q)}"))
            .GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("documentId").GetGuid()).ToList();

        (await Search("v0.3.0 3.5 report.pdf")).Should().Equal(ids["release"]);
        (await Search("example.com")).Should().Equal(ids["release"]);
        (await Search("foo@x.com")).Should().Equal(ids["release"]);
        (await Search("v0.3")).Should().Equal(new[] { ids["release"] }, "the last term is a prefix");
        (await Search("हिन्दी")).Should().Equal(ids["hindi"]);
        (await Search("ภาษาไทย")).Should().Equal(new[] { ids["thai"] }, "a prefix of the Thai run");
        (await Search("مَرْحَبًا")).Should().Equal(ids["arabic"]);
        (await Search("cafe\u0301")).Should().Equal(new[] { ids["french"] }, "an NFD query finds NFC text");
        (await Search("a&b|!c")).Should().Equal([ids["plain"]], "operators are text: a, b and c in a row");
        (await Search("a|z")).Should().BeEmpty("| isn't OR: 'a|z' is the phrase a z, which no document has");
        (await Search("x':* | !y")).Should().BeEmpty();
        (await Search("<marquee>")).Should().Equal(new[] { ids["tags"] }, "text in angle brackets isn't dropped as a tag");
        (await Search("marquee element")).Should().Equal(ids["tags"]);
        (await Search("kk<mm>nn")).Should().Equal(ids["tags"]);
        var hit = (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/search?q=marquee")).GetProperty("hits")[0];
        hit.GetProperty("snippetHtml").GetString().Should().Contain("<mark>marquee</mark>");

        var titled = await CreateAsync(client, slug, project, "Notes on <summary>");
        (await Search("summary")).Should().Equal(new[] { titled }, "titles too");
    }

    private static FakeCollabClient Collab(TemporaryDatabase database) => new()
    {
        OnCreate = (id, _) => database.ExecuteAsync($$"""
            INSERT INTO document_states (document_id, state, updated_at) VALUES ('{{id}}', '\x00', now());
            INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, editor_user_ids, created_at)
            SELECT gen_random_uuid(), id, 1, '\x00', '{"type":"doc"}', 'm', 'Created', ARRAY[created_by_user_id], now() FROM documents WHERE id = '{{id}}';
            """),
        RecordVersion = async (id, reason, name, userId) =>
        {
            var versionId = Guid.NewGuid();
            await database.ExecuteAsync($$"""
                INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, name, editor_user_ids, created_at)
                SELECT '{{versionId}}', '{{id}}', max(number) + 1, '\x00', '{"type":"doc"}', 'm', '{{reason}}', {{(name is null ? "NULL" : $"'{name}'")}},
                       ARRAY['{{userId}}'::uuid], now()
                FROM document_versions WHERE document_id = '{{id}}';
                """);
            return new CollabVersionRef(versionId, (int)await database.ScalarAsync($"SELECT number FROM document_versions WHERE id = '{versionId}'"));
        }
    };

    /// <summary>Writes a projection with this text, as the collab service does on a store.</summary>
    private static Task SetTextAsync(TemporaryDatabase database, Guid documentId, string text) =>
        database.ExecuteAsync($$"""
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{{documentId}}', 'h', '{"v":1}', 'm', '{{text.Replace("'", "''")}}', to_tsvector('simple', translate('{{text.Replace("'", "''")}}', '<>', '  ')), '{}', 0, now())
            ON CONFLICT (document_id) DO UPDATE SET plain_text = EXCLUDED.plain_text, search_vector = EXCLUDED.search_vector;
            """);

    private static ArxticApiFactory Factory(TemporaryDatabase database, ICollabClient collab) =>
        new(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            services => services.AddSingleton(collab),
            inMemoryUsers: false);

    private static async Task<(HttpClient Client, string Slug, Guid Project)> SetUpAsync(ArxticApiFactory factory)
    {
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        return (client, "acme", await CreateProjectAsync(client, "acme", "Notes"));
    }

    private static async Task<Guid> CreateProjectAsync(HttpClient client, string slug, string name) =>
        (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name })).Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("id").GetGuid();

    private static async Task<Guid> CreateAsync(HttpClient client, string slug, Guid project, string title)
    {
        var response = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }
}
