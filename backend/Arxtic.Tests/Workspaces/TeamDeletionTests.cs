using Arxtic.Application.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// A Team deleted in Accounts (docs/workspaces.md "Team deletion") is hidden at once (its members' tokens, which still list
/// it, get 404, and their collab connections end), then erased: its documents for good (in the collab service too),
/// archives, templates, workspace files (their objects too), its activity log and groups for sharing, projects,
/// memberships. Other teams are kept. A token issued before the deletion restores neither the Team nor its membership.
/// Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class TeamDeletionTests
{
    [PostgresFact]
    public async Task ADeletedTeam_IsHiddenAtOnce_ThenErased_AndOtherTeamsAreKept()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient
        {
            OnCreate = (id, _) => database.ExecuteAsync(
                $"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
        };
        var objects = new InMemoryObjectStore();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["Storage:Provider"] = "gcs",
                ["Storage:Gcs:Bucket"] = "files",
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(collab);
                services.AddSingleton<IObjectStore>(objects);
            },
            inMemoryUsers: false);
        var ada = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada",
            TestWorkspaces.Claim(TestWorkspaces.PersonalEntry("ada"), TestWorkspaces.TeamEntry("acme", revision: 3)), name: "Ada"));
        var bob = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob",
            TestWorkspaces.Claim(TestWorkspaces.TeamEntry("acme", "member", revision: 3), TestWorkspaces.TeamEntry("beta")), name: "Bob"));

        var ours = await CreateDocumentAsync(ada, "acme", "Ours");
        await CreateDocumentAsync(bob, "beta", "Theirs");
        var acmeId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'"))!);
        var bobId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'");
        var betaId = await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_beta'");
        // An export of each team, with its zip in the database: Acme's goes with the team.
        foreach (var (workspace, name) in new[] { (acmeId.ToString(), "acme"), (betaId!, "beta") })
            await database.ExecuteAsync($"""
                INSERT INTO archives (id, workspace_id, kind, scope, status, requested_by_user_id, file_name, storage, chunk_count,
                                      size_bytes, items_done, items_total, created_at, expires_at)
                VALUES (gen_random_uuid(), '{workspace}', 'Export', 'Workspace', 'Succeeded', '{bobId}', '{name}.zip', 'Database', 1, 3,
                        1, 1, now(), now() + interval '1 day');
                INSERT INTO archive_chunks (archive_id, index, data) SELECT id, 0, '\x010203' FROM archives WHERE file_name = '{name}.zip';
                """);
        // A template of each team, with an image kept as a workspace file (no document): one in an object store, one in
        // its row; an entry in each team's activity log, and a group for sharing with Bob in it.
        foreach (var (workspace, name) in new[] { (acmeId.ToString(), "acme"), (betaId!, "beta") })
        {
            objects.Objects[$"files/{name}.png"] = (new byte[] { 1, 2, 3 }, "image/png");
            await database.ExecuteAsync($"""
                INSERT INTO workspace_templates (id, workspace_id, name, description, content, sections, created_by_user_id,
                                                 created_at, updated_at)
                VALUES (gen_random_uuid(), '{workspace}', '{name} template', '', jsonb_build_object(), '[]', '{bobId}', now(), now());
                INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, storage_key, bytes,
                                            created_by_user_id, created_at)
                VALUES (gen_random_uuid(), '{workspace}', NULL, '{name}.png', 'image/png', 3, 'files/{name}.png', NULL, '{bobId}', now()),
                       (gen_random_uuid(), '{workspace}', NULL, '{name}-row.png', 'image/png', 3, NULL, '\x010203', '{bobId}', now());
                INSERT INTO workspace_activity (workspace_id, occurred_at, action, actor_user_id, target_label)
                VALUES ('{workspace}', now(), 'export.requested', '{bobId}', '{name}.zip');
                INSERT INTO share_groups (id, workspace_id, name, name_key, created_by_user_id, created_at, updated_at)
                VALUES (gen_random_uuid(), '{workspace}', '{name} group', '{name} group', '{bobId}', now(), now());
                INSERT INTO share_group_members (group_id, user_id, workspace_id, added_at)
                SELECT id, '{bobId}', '{workspace}', now() FROM share_groups WHERE name = '{name} group';
                """);
        }
        (await ListAsync(factory, after: null, limit: 1)).Should().Equal("ws_acme");
        (await ListAsync(factory, after: "ws_acme", limit: 100)).Should().Equal(["ws_beta"], "a Personal workspace goes with its person");

        // An object store that can't delete yet stops the erasure before any row goes: the file and its row stay to find, the
        // documents too. The team is hidden already, while its members' tokens still list it.
        objects.Failure = true;
        await FluentActions.Awaiting(() => EraseAsync(factory, "ws_acme", 4)).Should().ThrowAsync<StorageUnavailableException>();
        objects.Failure = false;
        (await ada.GetAsync("/api/workspaces/acme/documents")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await bob.GetAsync($"/api/workspaces/acme/documents/{ours}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        collab.Calls.Should().Contain($"disconnect-user {acmeId} {bobId}");
        (await database.ScalarAsync($"SELECT count(*) FROM document_files WHERE workspace_id = '{acmeId}'")).Should().Be(2);
        (await database.ScalarAsync("SELECT count(*) FROM documents")).Should().Be(2);
        (await ListAsync(factory, after: null, limit: 100)).Should().Equal("ws_acme", "ws_beta");

        await EraseAsync(factory, "ws_acme", 4);

        (await database.TextAsync("SELECT string_agg(title, ',') FROM documents")).Should().Be("Theirs");
        (await database.TextAsync("SELECT string_agg(\"Name\", ',') FROM \"Projects\"")).Should().Be("Theirs project");
        (await database.TextAsync("SELECT string_agg(file_name, ',') FROM archives")).Should().Be("beta.zip");
        (await database.ScalarAsync("SELECT count(*) FROM archive_chunks")).Should().Be(1, "the erased team's zip goes with it");
        (await database.TextAsync("SELECT string_agg(name, ',') FROM workspace_templates")).Should().Be("beta template");
        (await database.TextAsync("SELECT string_agg(name, ',' ORDER BY name COLLATE \"C\") FROM document_files WHERE document_id IS NULL"))
            .Should().Be("beta-row.png,beta.png");
        (await database.ScalarAsync($"SELECT count(*) FROM workspace_activity WHERE workspace_id = '{acmeId}'"))
            .Should().Be(0, "the erased team's activity log goes with it");
        (await database.ScalarAsync($"SELECT count(*) FROM workspace_activity WHERE workspace_id = '{betaId}' AND target_label = 'beta.zip'"))
            .Should().Be(1);
        (await database.TextAsync("SELECT string_agg(name, ',') FROM share_groups")).Should().Be("beta group");
        (await database.TextAsync("SELECT string_agg(workspace_id::text, ',') FROM share_group_members")).Should().Be(betaId);
        objects.Deleted.Should().Equal("files/acme.png");
        objects.Objects.Keys.Should().Equal("files/beta.png");
        collab.Calls.Should().Contain($"delete {ours}");
        (await ErasureCoverage.LeftoversOfWorkspaceAsync(database, acmeId)).Should().BeEmpty();
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{acmeId}'")).Should().Be(0);
        (await database.ScalarAsync("""
            SELECT count(*) FROM "Workspaces" WHERE "ExternalId" = 'ws_acme' AND "Slug" = 'acme'
              AND "DeletedAtUtc" IS NOT NULL AND "ErasedAtUtc" IS NOT NULL
            """)).Should().Be(1);
        (await bob.GetFromJsonAsync<JsonElement>("/api/workspaces/beta/documents")).EnumerateArray()
            .Select(d => d.GetProperty("title").GetString()).Should().Equal("Theirs");

        // A token issued before the deletion (revision 3) restores neither the Team nor Bob's membership.
        var stale = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob",
            TestWorkspaces.Claim(TestWorkspaces.TeamEntry("beta"), TestWorkspaces.TeamEntry("acme", "admin", revision: 3)), name: "Bob"));
        var listed = await stale.GetFromJsonAsync<JsonElement>("/api/workspaces");
        listed.EnumerateArray().Select(w => w.GetProperty("slug").GetString()).Should().Equal("beta");
        (await stale.GetAsync("/api/workspaces/acme/documents")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{acmeId}'")).Should().Be(0);

        (await ListAsync(factory, after: null, limit: 100)).Should().Equal("ws_beta");
    }

    [PostgresFact]
    public async Task WhileAnImportRuns_TheErasureWaits_ThenErasesWhatItWrote()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient
        {
            OnCreate = (id, _) => database.ExecuteAsync(
                $"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
        };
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
        var bob = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob", TestWorkspaces.Claim(TestWorkspaces.TeamEntry("acme")), name: "Bob"));
        await CreateDocumentAsync(bob, "acme", "Ours");
        var acmeId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'"))!);
        var bobId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'");
        var project = await database.TextAsync("SELECT project_id::text FROM documents WHERE title = 'Ours'");
        // A source with a snapshot, a check and an embedding queued; an export queued; an import running.
        var (source, snapshot, export, import, importJob) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await database.ExecuteAsync($"""
            INSERT INTO "Sources" ("Id", "ProjectId", "Name", "ConnectorType", "CheckInterval", "HealthStatus", "FailedChecks", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES ('{source}', '{project}', 'Feed', 'Manual', 'Daily', 'Unknown', 0, now(), now());
            INSERT INTO source_snapshots (id, source_id, fetched_at, item_keys, items, status)
            VALUES ('{snapshot}', '{source}', now(), '[]', '[]', 'Succeeded');
            INSERT INTO archives (id, workspace_id, project_id, kind, scope, status, requested_by_user_id, file_name, storage, chunk_count,
                                  size_bytes, items_done, items_total, created_at, expires_at)
            VALUES ('{export}', '{acmeId}', NULL, 'Export', 'Workspace', 'Queued', '{bobId}', 'acme.zip', NULL, 0, 0, 0, 0, now(), now() + interval '1 day'),
                   ('{import}', '{acmeId}', '{project}', 'Import', 'Project', 'Running', '{bobId}', 'notes.zip', 'Database', 1, 3, 0, 2,
                    now(), now() + interval '1 day');
            INSERT INTO archive_chunks (archive_id, index, data) VALUES ('{import}', 0, '\x010203');
            INSERT INTO "UpdateJobs" ("Id", "Kind", "TargetId", "Status", "Trigger", "AttemptCount", "MaxAttempts", "Postponements",
                                      "CreatedAtUtc", "ScheduledFor", "RequestedByUserId")
            VALUES (gen_random_uuid(), 'CheckSource', '{source}', 'Queued', 'Schedule', 0, 3, 0, now(), now(), NULL),
                   (gen_random_uuid(), 'EmbedSnapshot', '{snapshot}', 'Queued', 'SourceChange', 0, 3, 0, now(), now(), NULL),
                   (gen_random_uuid(), 'ExportArchive', '{export}', 'Queued', 'Manual', 0, 3, 0, now(), now(), '{bobId}'),
                   ('{importJob}', 'ImportArchive', '{import}', 'Running', 'Manual', 1, 3, 0, now(), now(), '{bobId}');
            """);

        // Hidden at once; nothing new starts on it, and while the import runs nothing else is erased.
        await FluentActions.Awaiting(() => EraseAsync(factory, "ws_acme", 2)).Should().ThrowAsync<ErasureWaitingException>();
        (await bob.GetAsync("/api/workspaces/acme/documents")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await database.ScalarAsync($"SELECT count(*) FROM \"Workspaces\" WHERE \"Id\" = '{acmeId}' AND \"ErasedAtUtc\" IS NULL")).Should().Be(1);
        (await database.TextAsync("SELECT string_agg(\"Kind\", ',') FROM \"UpdateJobs\"")).Should().Be("ImportArchive");
        (await database.ScalarAsync("SELECT count(*) FROM documents")).Should().Be(1);

        // The import ends, having written a document and a source into the project: the next attempt erases them too.
        await database.ExecuteAsync($"""
            UPDATE archives SET status = 'Succeeded', completed_at = now() WHERE id = '{import}';
            UPDATE "UpdateJobs" SET "Status" = 'Done' WHERE "Id" = '{importJob}';
            INSERT INTO documents (id, workspace_id, project_id, title, created_by_user_id, created_at, updated_at)
            VALUES (gen_random_uuid(), '{acmeId}', '{project}', 'Imported', '{bobId}', now(), now());
            INSERT INTO "Sources" ("Id", "ProjectId", "Name", "ConnectorType", "CheckInterval", "HealthStatus", "FailedChecks", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES (gen_random_uuid(), '{project}', 'Imported feed', 'Manual', 'Daily', 'Unknown', 0, now(), now());
            """);
        await EraseAsync(factory, "ws_acme", 2);
        (await database.ScalarAsync($"SELECT count(*) FROM \"Workspaces\" WHERE \"Id\" = '{acmeId}' AND \"ErasedAtUtc\" IS NOT NULL")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM documents")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM \"Sources\"")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM archives")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM \"UpdateJobs\"")).Should().Be(0);
        (await ErasureCoverage.LeftoversOfWorkspaceAsync(database, acmeId)).Should().BeEmpty();
    }

    private static async Task<Guid> CreateDocumentAsync(HttpClient client, string slug, string title)
    {
        var project = (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name = $"{title} project" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<IReadOnlyList<string>> ListAsync(ArxticApiFactory factory, string? after, int limit)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ITeamEraser>().ListAsync(after, limit, CancellationToken.None);
    }

    private static async Task EraseAsync(ArxticApiFactory factory, string workspaceId, long revision)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ITeamEraser>().EraseAsync(workspaceId, revision, CancellationToken.None);
    }
}
