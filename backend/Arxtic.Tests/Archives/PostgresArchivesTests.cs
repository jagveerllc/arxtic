using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Archives;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Worker;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Archives;

/// <summary>
/// Project archives end to end on a real database (C48): export and download, imports of other apps' zips and of
/// Arxtic's own, and hostile zips. The collab service is faked by a client that writes the rows the real one would;
/// jobs are run by hand. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresArchivesTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [PostgresFact]
    public async Task Export_WritesMarkdownFilesAndAManifest_DownloadableOnlyByItsSignedLink()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Roadmap");
        var document = await CreateDocumentAsync(client, slug, project, "Pricing");
        var file = Guid.NewGuid();
        await database.ExecuteAsync($$"""
            INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, bytes, created_by_user_id, created_at)
            SELECT '{{file}}', workspace_id, id, 'chart.png', 'image/png', {{Png.Length}}, decode('{{Convert.ToHexString(Png)}}', 'hex'), created_by_user_id, now()
            FROM documents WHERE id = '{{document}}';
            """);
        // The image is still only in the live document.
        collab.LiveProjections[document] = FakeCollabClient.ProjectionOf("Starter is $12") with { Files = [file] };

        var created = await client.PostAsync($"/api/workspaces/{slug}/projects/{project}/export", null);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var archive = await created.Content.ReadFromJsonAsync<JsonElement>();
        archive.GetProperty("status").GetString().Should().Be("Queued");
        archive.GetProperty("fileName").GetString().Should().MatchRegex(@"^.+-Roadmap-\d{4}-\d{2}-\d{2}\.zip$");
        var id = archive.GetProperty("id").GetGuid();

        await RunJobAsync(factory, archive.GetProperty("jobId").GetGuid());

        var done = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives/{id}");
        done.GetProperty("status").GetString().Should().Be("Succeeded", done.ToString());
        done.GetProperty("report").GetProperty("documents").GetInt32().Should().Be(1);
        done.GetProperty("report").GetProperty("files").GetInt32().Should().Be(1);
        var url = done.GetProperty("downloadUrl").GetString()!;

        // The link is the key: no sign-in, no other archive, nothing once tampered with.
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Clear();
        var download = await anonymous.GetAsync(url);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        download.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        (await anonymous.GetAsync(url.Replace("sig=", "sig=x"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(url.Replace(id.ToString(), Guid.NewGuid().ToString()))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var bytes = await download.Content.ReadAsByteArrayAsync();
        using var zip = new ZipArchive(new MemoryStream(bytes));
        zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo("arxtic.json", "Roadmap/Pricing.md", "Roadmap/Pricing/chart.png");
        Text(zip, "Roadmap/Pricing.md").Should().StartWith("---\ntitle: \"Pricing\"\n---\n\n## Pricing");
        Bytes(zip, "Roadmap/Pricing/chart.png").Should().Equal(Png);
        var manifestText = Text(zip, "arxtic.json");
        var manifest = JsonDocument.Parse(manifestText).RootElement;
        manifest.GetProperty("format").GetString().Should().Be("arxtic-archive");
        var exported = manifest.GetProperty("projects")[0].GetProperty("documents")[0];
        exported.GetProperty("path").GetString().Should().Be("Roadmap/Pricing.md");
        exported.GetProperty("files")[0].GetProperty("path").GetString().Should().Be("Roadmap/Pricing/chart.png");
        var userId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" LIMIT 1");
        manifestText.Should().NotContain(userId!, "no person's id is in an archive");
        collab.PostedExports.Should().ContainSingle().Which.Request.Paths!.Files.Should()
            .Equal(new Dictionary<Guid, string> { [file] = "Pricing/chart.png" });

        // Deleting it takes the zip with it.
        (await client.DeleteAsync($"/api/workspaces/{slug}/archives/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anonymous.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(0);
        (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives")).GetArrayLength().Should().Be(0);
    }

    [PostgresFact]
    public async Task Export_SaysNothingOfTheDocumentsThatAreHiddenFromWhoeverAsksForIt()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        var owner = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var viewer = factory.SignedIn("user|vera", "Vera", TestWorkspaces.TeamEntry(role: "viewer"));
        var project = await CreateProjectAsync(owner, "acme", "Roadmap");
        await CreateDocumentAsync(owner, "acme", project, "Pricing");
        var hidden = await CreateDocumentAsync(owner, "acme", project, "Layoffs in March");
        await database.ExecuteAsync($"UPDATE documents SET restricted = true WHERE id = '{hidden}'");

        (await ExportedAsync(viewer)).Should().Be(1);
        collab.PostedExports.Should().ContainSingle().Which.Request.Paths!.Documents.Should().BeEmpty("a link there would name the other one");
        (await ExportedAsync(owner)).Should().Be(2);

        async Task<int> ExportedAsync(HttpClient client)
        {
            var archive = await (await client.PostAsync($"/api/workspaces/acme/projects/{project}/export", null)).Content.ReadFromJsonAsync<JsonElement>();
            await RunJobAsync(factory, archive.GetProperty("jobId").GetGuid());
            var done = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/archives/{archive.GetProperty("id").GetGuid()}");
            done.GetProperty("itemsTotal").GetInt32().Should().Be(done.GetProperty("report").GetProperty("documents").GetInt32());
            return done.GetProperty("itemsTotal").GetInt32();
        }
    }

    [PostgresFact]
    public async Task WithAnObjectStore_AZipIsKeptThere_ReadBack_AndDeletedWithItsArchive()
    {
        await using var database = TemporaryDatabase.Create();
        var objects = new InMemoryObjectStore();
        var stores = new Dictionary<string, string?> { ["Storage:Provider"] = "gcs", ["Storage:Gcs:Bucket"] = "files" };
        await using var factory = Factory(database, SqlWritingCollab(database), stores, objects);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Imported");
        // Two parts: one full chunk and the rest.
        var noise = new byte[ArchiveStore.ChunkBytes + 1024];
        Random.Shared.NextBytes(noise);
        var zip = Zip(("Notes.md", "Starter is $12"u8.ToArray()), ("Notes.bin", noise));

        var archive = await (await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", zip, "notes.zip"))
            .Content.ReadFromJsonAsync<JsonElement>();
        var id = archive.GetProperty("id").GetGuid();
        objects.Objects.Keys.Should().HaveCount(2).And.OnlyContain(key => key.StartsWith("archives/") && key.Contains(id.ToString()));
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(0);

        await RunJobAsync(factory, archive.GetProperty("jobId").GetGuid());

        (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives/{id}")).GetProperty("report")
            .GetProperty("documents").GetInt32().Should().Be(1);
        objects.Objects.Should().BeEmpty("the upload goes once it is imported");
    }

    [PostgresFact]
    public async Task Import_OfAnotherAppsZip_CreatesDocumentsWithTheirImagesAndLinks_AndReportsTheRest()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Imported");
        const string RoadmapId = "0123456789abcdef0123456789abcdef";
        const string PricingId = "abcdef0123456789abcdef0123456789";

        var zip = Zip(
            ($"Export/Roadmap {RoadmapId}.md", Encoding.UTF8.GetBytes(
                $"# Roadmap\n\nSee [the pricing](Pricing%20{PricingId}.md#tiers)\n![chart](Roadmap%20{RoadmapId}/chart.png)\n" +
                "[[Pricing " + PricingId + "]] and [away](https://example.com) and [nowhere](missing.md)")),
            ($"Export/Pricing {PricingId}.md", "---\ntitle: Pricing plans\n---\nStarter is $12"u8.ToArray()),
            ($"Export/Roadmap {RoadmapId}/chart.png", Png),
            ("Export/Tasks.csv", "a,b"u8.ToArray()),
            ("__MACOSX/Export/._Tasks.csv", "x"u8.ToArray()));

        var response = await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", zip, "Notion export.zip");
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var archive = await response.Content.ReadFromJsonAsync<JsonElement>();
        archive.GetProperty("kind").GetString().Should().Be("Import");
        archive.GetProperty("fileName").GetString().Should().Be("Notion export.zip");
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(1, "the upload waits for its job");

        await RunJobAsync(factory, archive.GetProperty("jobId").GetGuid());

        var done = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives/{archive.GetProperty("id").GetGuid()}");
        done.GetProperty("status").GetString().Should().Be("Succeeded", done.ToString());
        var report = done.GetProperty("report");
        report.GetProperty("documents").GetInt32().Should().Be(2);
        report.GetProperty("files").GetInt32().Should().Be(1);
        report.GetProperty("skipped").EnumerateArray().Select(s => s.GetProperty("path").GetString())
            .Should().Contain("Export/Tasks.csv").And.NotContain(p => p!.StartsWith("__MACOSX"));
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(0, "the upload goes once it is imported");

        var titles = await database.TextAsync($"SELECT string_agg(title, '|' ORDER BY title) FROM documents WHERE project_id = '{project}'");
        titles.Should().Be("Pricing plans|Roadmap");
        var roadmap = Guid.Parse((await database.TextAsync($"SELECT id::text FROM documents WHERE title = 'Roadmap'"))!);
        var pricing = Guid.Parse((await database.TextAsync($"SELECT id::text FROM documents WHERE title = 'Pricing plans'"))!);
        var stored = await database.TextAsync($"SELECT id::text FROM document_files WHERE document_id = '{roadmap}'");
        stored.Should().NotBeNull("the image is a file of the document that shows it");

        var json = collab.Created[roadmap]!.Json!.Value.GetRawText();
        json.Should().Contain($"\"fileId\":\"{stored}\"");
        json.Should().Contain($"arxtic-document:{pricing:D}");
        json.Should().Contain("https://example.com");
        json.Should().NotContain("arxtic-import:").And.NotContain("missing.md");
        json.Should().NotContain("# Roadmap", "the heading that gave the title goes");
    }

    [PostgresFact]
    public async Task Import_OfArxticsOwnArchive_RecreatesLiveSectionsAskingFirst_AndOnlySafeSources()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Restored");
        (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects/{project}/sources",
            new { connectorType = "Manual", name = "Notes", connectionConfig = "{}" })).EnsureSuccessStatusCode();

        Guid notes = Guid.NewGuid(), web = Guid.NewGuid(), upload = Guid.NewGuid(), summary = Guid.NewGuid(), digest = Guid.NewGuid();
        var manifest = new
        {
            format = "arxtic-archive",
            version = 1,
            scope = "project",
            projects = new[]
            {
                new
                {
                    id = Guid.NewGuid(), name = "Old", folder = "Old",
                    documents = new object[]
                    {
                        new
                        {
                            id = Guid.NewGuid(), title = "Weekly", path = "Old/Weekly.md", brief = "What changed this week",
                            liveSections = new object[]
                            {
                                new
                                {
                                    id = summary, title = "Summary", instruction = "Summarize the notes", mode = "keepCurrent", changes = "applyAutomatically",
                                    rhythm = new { kind = "weekly", time = "09:00", weekday = "monday", timeZone = "Europe/Paris" },
                                    inputs = new object[]
                                    {
                                        new { kind = "source", sourceId = notes },
                                        new { kind = "source", sourceId = web },
                                        new { kind = "section", sectionId = digest }
                                    }
                                }
                            }
                        },
                        new
                        {
                            id = Guid.NewGuid(), title = "Digest", path = "Old/Digest.md",
                            liveSections = new object[] { new { id = digest, title = "Digest", instruction = "Digest", inputs = new object[] { new { kind = "source", sourceId = upload } } } }
                        }
                    }
                }
            },
            sources = new object[]
            {
                new { id = notes, projectId = Guid.NewGuid(), name = "Notes", connector = "manual" },
                new { id = web, projectId = Guid.NewGuid(), name = "Pricing page", connector = "webPage", config = new { url = "https://example.com" }, secretsLeftOut = true },
                new { id = upload, projectId = Guid.NewGuid(), name = "Spec.pdf", connector = "staticDoc" }
            }
        };
        var zip = Zip(
            ("arxtic.json", JsonSerializer.SerializeToUtf8Bytes(manifest)),
            ("Old/Weekly.md", "---\ntitle: \"Weekly\"\n---\n\nThe week"u8.ToArray()),
            ("Old/Digest.md", "---\ntitle: \"Digest\"\n---\n\nThe digest"u8.ToArray()));

        var response = await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", zip, "arxtic.zip");
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var archive = await response.Content.ReadFromJsonAsync<JsonElement>();
        await RunJobAsync(factory, archive.GetProperty("jobId").GetGuid());

        var done = await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives/{archive.GetProperty("id").GetGuid()}");
        done.GetProperty("status").GetString().Should().Be("Succeeded", done.ToString());
        done.GetProperty("report").GetProperty("liveSections").GetInt32().Should().Be(2);
        var reasons = done.GetProperty("report").GetProperty("skipped").EnumerateArray().Select(s => s.GetProperty("reason").GetString()).ToList();
        reasons.Should().Contain(r => r!.Contains("held a secret")).And.Contain(r => r!.Contains("content isn't in the archive"));

        (await database.TextAsync("SELECT string_agg(changes || ':' || rhythm_kind, ',' ORDER BY title) FROM live_sections"))
            .Should().Be("AskFirst:OnChange,AskFirst:Weekly", "every imported section asks first");
        (await database.TextAsync("SELECT brief FROM documents WHERE title = 'Weekly'")).Should().Be("What changed this week");
        (await database.ScalarAsync("SELECT count(*) FROM \"Sources\"")).Should().Be(1, "the project's Notes source is used, nothing unsafe is made");
        var inputs = await database.TextAsync("""
            SELECT string_agg(i.kind, ',' ORDER BY i.kind) FROM live_section_inputs i JOIN live_sections s ON s.id = i.section_id WHERE s.title = 'Summary'
            """);
        inputs.Should().Be("Section,Source", "the Notes source and the Digest section; the page with a secret is left out");
    }

    [PostgresFact]
    public async Task Import_RefusesHostileZips_AtOnce_AndKeepsNothing()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Imported");

        foreach (var hostile in new[]
                 {
                     Zip(("../evil.md", "x"u8.ToArray())),
                     Zip(("a.md", "x"u8.ToArray()), ("A.MD", "y"u8.ToArray())),
                     Zip(("bomb.md", new byte[8 * 1024 * 1024])),
                     "not a zip"u8.ToArray()
                 })
        {
            var response = await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", hostile, "x.zip");
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().EndWith("invalid-archive");
        }
        (await database.ScalarAsync("SELECT count(*) FROM archives")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(0);
    }

    [PostgresFact]
    public async Task Import_ResumedAfterAnInterruption_ConnectsAndCountsWhatTheFirstAttemptMade()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        var write = collab.OnCreate!;
        var creates = 0;
        collab.OnCreate = (id, projection) => ++creates == 2 ? throw new CollabUnavailableException("down") : write(id, projection);
        await using var factory = Factory(database, collab, new Dictionary<string, string?>
        {
            ["Ai:Provider"] = "openai", ["Ai:BaseUrl"] = "http://model.test/v1", ["Ai:ApiKey"] = "test", ["Ai:Model"] = "small", ["Ai:Models:0:Id"] = "small", ["Ai:Models:1:Id"] = "large"
        });
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Restored");
        Guid digest = Guid.NewGuid(), summary = Guid.NewGuid();
        object Section(Guid id, string title, string? model, params object[] inputs) => new { id, title, instruction = title, model, inputs };
        var manifest = new
        {
            format = "arxtic-archive",
            version = 1,
            scope = "project",
            projects = new[]
            {
                new
                {
                    id = Guid.NewGuid(), name = "Old", folder = "Old",
                    documents = new object[]
                    {
                        new { id = Guid.NewGuid(), title = "Digest", path = "Old/Digest.md", brief = "Every change", liveSections = new[] { Section(digest, "Digest", "large") } },
                        new
                        {
                            id = Guid.NewGuid(), title = "Weekly", path = "Old/Weekly.md",
                            liveSections = new[] { Section(summary, "Summary", "retired", new { kind = "section", sectionId = digest }) }
                        }
                    }
                }
            }
        };
        var zip = Zip(
            ("arxtic.json", JsonSerializer.SerializeToUtf8Bytes(manifest)),
            ("Old/Digest.md", "The digest\n![chart](chart.png)"u8.ToArray()),
            ("Old/Weekly.md", "The week"u8.ToArray()),
            ("Old/chart.png", Png));
        var archive = await (await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", zip, "arxtic.zip")).Content.ReadFromJsonAsync<JsonElement>();
        var jobId = archive.GetProperty("jobId").GetGuid();

        await FluentActions.Awaiting(() => RunJobAsync(factory, jobId)).Should().ThrowAsync<CollabUnavailableException>();
        await database.ExecuteAsync("UPDATE documents SET brief = NULL");
        (await database.ScalarAsync("SELECT count(*) FROM documents d JOIN document_projections p ON p.document_id = d.id")).Should().Be(1);

        await RunJobAsync(factory, jobId, retry: true);

        var report = (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/archives/{archive.GetProperty("id").GetGuid()}")).GetProperty("report");
        (report.GetProperty("documents").GetInt32(), report.GetProperty("liveSections").GetInt32(), report.GetProperty("files").GetInt32()).Should().Be((2, 2, 1));
        report.GetProperty("skipped").EnumerateArray().Select(s => s.GetProperty("reason").GetString()).Should()
            .ContainSingle("the image the first attempt stored is shown").Which.Should().Contain("doesn't offer the one it had");
        (await database.TextAsync("SELECT brief FROM documents WHERE title = 'Digest'")).Should().Be("Every change");
        (await database.TextAsync("""
            SELECT u.title FROM live_section_inputs i JOIN live_sections s ON s.id = i.section_id JOIN live_sections u ON u.id = i.upstream_section_id
            WHERE s.title = 'Summary'
            """)).Should().Be("Digest", "a section made by the first attempt is still an input");
        (await database.TextAsync("SELECT string_agg(coalesce(ai_model, 'default'), ',' ORDER BY title) FROM live_sections")).Should().Be("large,default");
    }

    [PostgresFact]
    public async Task Import_IsRefusedOverItsSizeCap_AndForArchivedProjects()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database), new Dictionary<string, string?> { ["Archives:MaxImportBytes"] = "1048576" });
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Imported");

        var tooLarge = await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", new byte[1024 * 1024 + 1], "x.zip");
        tooLarge.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        (await client.PostAsync($"/api/workspaces/{slug}/projects/{project}/archive", null)).EnsureSuccessStatusCode();
        var archived = await UploadAsync(client, $"/api/workspaces/{slug}/projects/{project}/import", Zip(("a.md", "a"u8.ToArray())), "x.zip");
        archived.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task RunJobAsync(ArxticApiFactory factory, Guid jobId, bool retry = false)
    {
        using var scope = factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
        var job = await jobs.GetByIdAsync(jobId) ?? throw new InvalidOperationException("No such job");
        if (retry)
            job.RecoverFromStuck("The worker stopped.");
        job.Claim("test");
        await jobs.SaveChangesAsync();
        var handler = scope.ServiceProvider.GetServices<IJobHandler>().Single(h => h.CanRun(job));
        await handler.RunAsync(job, CancellationToken.None);
        job.MarkDone();
        await jobs.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string url, byte[] zip, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(zip);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(part, "file", fileName);
        return await client.PostAsync(url, form);
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                stream.Write(content);
            }
        }
        return buffer.ToArray();
    }

    private static string Text(ZipArchive zip, string name) => Encoding.UTF8.GetString(Bytes(zip, name));

    private static byte[] Bytes(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static async Task<Guid> CreateProjectAsync(HttpClient client, string slug, string name) =>
        (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name })).Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("id").GetGuid();

    private static async Task<Guid> CreateDocumentAsync(HttpClient client, string slug, Guid project, string title)
    {
        var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title, content = new { markdown = "Starter is $12" } });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>Writes what the collab service writes on create: the state, a projection and version 1.</summary>
    private static FakeCollabClient SqlWritingCollab(TemporaryDatabase database) => new()
    {
        OnCreate = (id, projection) => database.ExecuteAsync($$"""
            INSERT INTO document_states (document_id, state, updated_at) VALUES ('{{id}}', '\x00', now());
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{{id}}', 'hash', '{{JsonSerializer.Serialize(projection, new JsonSerializerOptions(JsonSerializerDefaults.Web))}}', 'm', 'p',
                    to_tsvector('simple', 'p'), ARRAY[]::uuid[], {{projection.WordCount}}, now());
            INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, editor_user_ids, created_at)
            VALUES (gen_random_uuid(), '{{id}}', 1, '\x00', '{"type":"doc"}', 'm', 'Created', '{}', now());
            """)
    };

    private static ArxticApiFactory Factory(TemporaryDatabase database, ICollabClient collab, Dictionary<string, string?>? extra = null,
        IObjectStore? objects = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = database.ConnectionString,
            ["Database:Migrate"] = "startup",
            ["App:Role"] = "api"
        };
        foreach (var (key, value) in extra ?? [])
            settings[key] = value;
        return new ArxticApiFactory(settings, services =>
        {
            services.AddSingleton(collab);
            if (objects is not null)
                services.AddSingleton(objects);
        }, inMemoryUsers: false);
    }
}
