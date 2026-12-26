using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// Someone deleted their account (docs/workspaces.md "Account deletion"): their Personal workspace's documents are deleted
/// for good (in the collab service too), its projects go and the workspace is deleted; their memberships and the user go;
/// a team keeps its content; their token is refused with 403 <c>account-deleted</c>. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class AccountDeletionTests
{
    private static readonly string Personal = TestWorkspaces.PersonalEntry("ada");

    private static string Team(string role) => TestWorkspaces.TeamEntry("acme", role);

    [PostgresFact]
    public async Task ADeletedAccount_IsErased_ItsTeamsKeepTheirContent_AndItsTokenIsRefused()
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
        var adaClaim = $"[{Personal},{Team("owner")}]";
        var ada = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", adaClaim, name: "Ada"));
        var bob = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob", $"[{Team("member")}]", name: "Bob"));

        var mine = await CreateDocumentAsync(ada, "ada", "Mine");
        var ours = await CreateDocumentAsync(ada, "acme", "Ours");
        (await ada.PutAsync($"/api/workspaces/acme/documents/{ours}/star", null)).EnsureSuccessStatusCode();
        (await ada.PostAsync($"/api/workspaces/acme/documents/{ours}/visits", null)).EnsureSuccessStatusCode();
        (await bob.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var adaId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|ada'");
        (await database.ScalarAsync($"SELECT count(*) FROM document_stars WHERE user_id = '{adaId}'")).Should().Be(1);
        // She owns and verified the team's document, and set her own project's review interval (C12.2).
        (await ada.PutAsJsonAsync($"/api/workspaces/acme/documents/{ours}/review", new { ownerUserId = adaId })).EnsureSuccessStatusCode();
        (await ada.PostAsJsonAsync($"/api/workspaces/acme/documents/{ours}/review/verify", new { note = "Fine" })).EnsureSuccessStatusCode();
        // The team's weekly report goes to her and to Bob (C12.4).
        var bobId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'");
        (await ada.PutAsJsonAsync($"/api/workspaces/acme/documents/{ours}/report", new { weekday = "Monday", time = "09:00", timezone = "UTC", readers = new[] { adaId, bobId } }))
            .EnsureSuccessStatusCode();
        var personalProject = await database.TextAsync("SELECT project_id::text FROM documents WHERE title = 'Mine'");
        (await ada.PutAsJsonAsync($"/api/workspaces/ada/projects/{personalProject}/review-settings", new { intervalDays = 30 })).EnsureSuccessStatusCode();
        // A template in each workspace, with an image kept as a workspace file (no document).
        foreach (var external in new[] { "ws_ada", "ws_acme" })
            await database.ExecuteAsync($"""
                INSERT INTO workspace_templates (id, workspace_id, name, description, content, sections, created_by_user_id,
                                                 created_at, updated_at)
                SELECT gen_random_uuid(), "Id", '{external}', '', jsonb_build_object(), '[]', '{adaId}', now(), now()
                FROM "Workspaces" WHERE "ExternalId" = '{external}';
                INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, bytes, created_by_user_id,
                                            created_at)
                SELECT gen_random_uuid(), "Id", NULL, '{external}.png', 'image/png', 3, '\x010203', '{adaId}', now()
                FROM "Workspaces" WHERE "ExternalId" = '{external}';
                """);

        var personalId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_ada'"))!);

        await EraseAsync(factory, database, "user|ada");
        await EraseAsync(factory, database, "user|never-here");

        (await ErasureCoverage.LeftoversOfPersonAsync(database, Guid.Parse(adaId!))).Should().BeEmpty();
        (await ErasureCoverage.LeftoversOfWorkspaceAsync(database, personalId, rowGone: true)).Should().BeEmpty();

        (await database.ScalarAsync("SELECT count(*) FROM \"Users\" WHERE \"Sub\" = 'user|ada'")).Should().Be(0);
        (await database.TextAsync("SELECT string_agg(title, ',') FROM documents")).Should().Be("Ours", "the team keeps its content");
        (await database.TextAsync("SELECT string_agg(\"Name\", ',') FROM \"Projects\"")).Should().Be("Ours project");
        collab.Calls.Should().Contain($"delete {mine}");
        (await database.ScalarAsync("SELECT count(*) FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_ada'")).Should().Be(0, "her Personal workspace goes with its content");
        (await database.ScalarAsync("SELECT count(*) FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme' AND \"DeletedAtUtc\" IS NULL")).Should().Be(1);
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"UserId\" = '{adaId}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM document_stars WHERE user_id = '{adaId}'")).Should().Be(0, "her stars go with her");
        (await database.ScalarAsync($"SELECT count(*) FROM document_visits WHERE user_id = '{adaId}'")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM document_reviews WHERE owner_user_id IS NULL AND verified_at IS NOT NULL"))
            .Should().Be(1, "the team's document keeps its verification, with nobody to remind");
        (await database.ScalarAsync("SELECT count(*) FROM document_verifications")).Should().Be(1);
        (await database.TextAsync("SELECT array_to_string(reader_user_ids, ',') FROM weekly_reports")).Should().Be(bobId);
        (await database.ScalarAsync("SELECT count(*) FROM project_review_settings")).Should().Be(0);
        (await database.TextAsync("SELECT string_agg(name, ',') FROM workspace_templates")).Should().Be("ws_acme", "the team keeps its template");
        (await database.TextAsync("SELECT string_agg(name, ',') FROM document_files WHERE document_id IS NULL")).Should().Be("ws_acme.png");

        // Her token, issued before the deletion, can't start her afresh.
        var refused = await OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", adaClaim, name: "Ada")).GetAsync("/api/workspaces");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("account-deleted");
        (await database.ScalarAsync("SELECT count(*) FROM \"Users\" WHERE \"Sub\" = 'user|ada'")).Should().Be(0);
        (await bob.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents")).EnumerateArray()
            .Select(d => d.GetProperty("title").GetString()).Should().Equal("Ours");
    }

    [PostgresFact]
    public async Task AFullLengthSubject_CanSignInAndIsErasedAndRefusedAfterDeletion()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(new FakeCollabClient());
            },
            inMemoryUsers: false);
        var sub = new string('a', 255);
        var client = OidcTestTokens.Client(factory, OidcTestTokens.Token(sub, $"[{Personal}]", name: "Ada", email: "ada@example.com"));
        (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        await EraseAsync(factory, database, sub);
        (await database.ScalarAsync("""SELECT count(*) FROM "Users" WHERE length("Sub") = 255""")).Should().Be(0);
        (await client.GetAsync("/api/workspaces")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [PostgresFact]
    public async Task ADeletedAccount_IsRefusedAtOnce_WaitsForItsImport_ThenLeavesNothingThatNamesThem()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new FakeCollabClient
        {
            OnCreate = (id, _) => database.ExecuteAsync(
                $"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
        };
        var google = new FakeOAuthProvider();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["App:SigningSecret"] = TestCredentials.Secret
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(collab);
                // The fake stands in for Google, which gets back what she signed in with.
                services.RemoveAll<OAuthProvider>();
                services.AddSingleton<OAuthProvider>(google);
            },
            inMemoryUsers: false);
        var adaClaim = $"[{Personal},{Team("owner")}]";
        var ada = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", adaClaim, name: "Ada"));
        var bob = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|bob", $"[{Team("member")}]", name: "Bob"));
        await CreateDocumentAsync(ada, "ada", "Mine");
        var ours = await CreateDocumentAsync(ada, "acme", "Ours");
        (await bob.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
        var adaId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|ada'"))!);
        var bobId = await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'");
        var personalId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_ada'"))!);
        var acmeId = await database.TextAsync("SELECT \"Id\"::text FROM \"Workspaces\" WHERE \"ExternalId\" = 'ws_acme'");
        var personalProject = Guid.Parse((await database.TextAsync("SELECT project_id::text FROM documents WHERE title = 'Mine'"))!);
        var teamProject = Guid.Parse((await database.TextAsync("SELECT project_id::text FROM documents WHERE title = 'Ours'"))!);

        // Google Drive, connected by her in her Personal project and in the team's.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<IOutsideAccounts>();
            foreach (var (project, which) in new[] { (personalProject, "personal"), (teamProject, "team") })
                await accounts.ConnectAsync(new NewOutsideAccount(project, "google", new OutsideProfile($"account-{which}", "Drive"), adaId)
                {
                    Tokens = new OAuthTokens($"access-{which}", $"refresh-{which}", DateTimeOffset.UtcNow.AddHours(1), "read")
                }, CancellationToken.None);
        }
        // In the team: suggestions by her, her agent and the assistant for her, and one by Bob; a notification she
        // caused in Bob's inbox, and one nobody did; a section run she asked for. In her Personal workspace: a source
        // whose last check stays as a job, and an import that is still running.
        var source = Guid.NewGuid();
        var import = Guid.NewGuid();
        var importJob = Guid.NewGuid();
        await database.ExecuteAsync($"""
            INSERT INTO suggestions (id, workspace_id, document_id, author_kind, author_user_id, author_name, summary, status, direct,
                                     created_at, blocks, accepted_blocks, rejected_blocks)
            VALUES (gen_random_uuid(), '{acmeId}', '{ours}', 'Person', '{adaId}', 'Ada', 'Ada suggested changes to 2 blocks', 'Pending',
                    false, now(), '[]', '[]', '[]'),
                   (gen_random_uuid(), '{acmeId}', '{ours}', 'Agent', '{adaId}', 'Claude (Ada''s agent)', 'Tighten the intro', 'Pending',
                    false, now(), '[]', '[]', '[]'),
                   (gen_random_uuid(), '{acmeId}', '{ours}', 'Assistant', '{adaId}', 'Arxtic for Ada', 'Arxtic for Ada fixed a date',
                    'Pending', false, now(), '[]', '[]', '[]'),
                   (gen_random_uuid(), '{acmeId}', '{ours}', 'Person', '{bobId}', 'Bob', 'Bob suggested changes to 1 block', 'Pending',
                    false, now(), '[]', '[]', '[]');
            INSERT INTO notifications (id, workspace_id, user_id, kind, document_id, title, body, created_at, actor_user_id)
            VALUES (gen_random_uuid(), '{acmeId}', '{bobId}', 'Mention', '{ours}', 'Ada mentioned you in Ours', '', now(), '{adaId}'),
                   (gen_random_uuid(), '{acmeId}', '{bobId}', 'SectionStale', '{ours}', 'Intro: inputs changed', '', now(), NULL);
            INSERT INTO "UpdateJobs" ("Id", "Kind", "TargetId", "Status", "Trigger", "AttemptCount", "MaxAttempts", "Postponements",
                                      "CreatedAtUtc", "ScheduledFor", "RequestedByUserId")
            VALUES (gen_random_uuid(), 'RunSection', gen_random_uuid(), 'Done', 'Manual', 1, 3, 0, now(), now(), '{adaId}'),
                   (gen_random_uuid(), 'CheckSource', '{source}', 'Done', 'Schedule', 1, 3, 0, now(), now(), NULL),
                   ('{importJob}', 'ImportArchive', '{import}', 'Running', 'Manual', 1, 3, 0, now(), now(), '{adaId}');
            INSERT INTO "Sources" ("Id", "ProjectId", "Name", "ConnectorType", "CheckInterval", "HealthStatus", "FailedChecks", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES ('{source}', '{personalProject}', 'Feed', 'Manual', 'Daily', 'Unknown', 0, now(), now());
            INSERT INTO archives (id, workspace_id, project_id, kind, scope, status, requested_by_user_id, file_name, storage, chunk_count,
                                  size_bytes, items_done, items_total, created_at, expires_at)
            VALUES ('{import}', '{personalId}', '{personalProject}', 'Import', 'Project', 'Running', '{adaId}', 'notes.zip', 'Database', 1, 3,
                    0, 1, now(), now() + interval '1 day');
            INSERT INTO archive_chunks (archive_id, index, data) VALUES ('{import}', 0, '\x010203');
            """);

        // Refused at once, while the erasure waits for the import: her token, and her Personal workspace for anyone.
        await FluentActions.Awaiting(() => EraseAsync(factory, database, "user|ada")).Should().ThrowAsync<ErasureWaitingException>();
        var refused = await ada.GetAsync("/api/workspaces");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("account-deleted");
        (await database.ScalarAsync($"SELECT count(*) FROM \"Workspaces\" WHERE \"Id\" = '{personalId}' AND \"DeletedAtUtc\" IS NOT NULL"))
            .Should().Be(1, "it is hidden at once");
        (await database.ScalarAsync("SELECT count(*) FROM documents WHERE title = 'Mine'")).Should().Be(1, "the import may still write");
        collab.Calls.Should().Contain($"disconnect-user {acmeId} {adaId}");
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{acmeId}' AND \"UserId\" = '{adaId}'"))
            .Should().Be(0, "she is no longer the team's member");

        // The import ends (its job wrote one more document): the next attempt erases everything.
        await database.ExecuteAsync($"""
            UPDATE archives SET status = 'Succeeded', completed_at = now() WHERE id = '{import}';
            UPDATE "UpdateJobs" SET "Status" = 'Done' WHERE "Id" = '{importJob}';
            INSERT INTO documents (id, workspace_id, project_id, title, created_by_user_id, created_at, updated_at)
            VALUES (gen_random_uuid(), '{personalId}', '{personalProject}', 'Imported', '{adaId}', now(), now());
            """);
        await EraseAsync(factory, database, "user|ada");

        (await database.TextAsync("SELECT string_agg(title, ',') FROM documents")).Should().Be("Ours");
        (await database.ScalarAsync("SELECT count(*) FROM archives")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM \"UpdateJobs\" WHERE \"TargetId\" IN ('{source}', '{import}')"))
            .Should().Be(0, "the jobs of what was erased go with it");
        (await database.ScalarAsync("SELECT count(*) FROM \"UpdateJobs\" WHERE \"Kind\" = 'RunSection' AND \"RequestedByUserId\" IS NULL"))
            .Should().Be(1, "the team's job no longer names her");
        (await database.TextAsync("""
            SELECT string_agg(author_kind || ': ' || author_name || ': ' || summary, ' | ' ORDER BY author_kind, author_name) FROM suggestions
            """)).Should().Be(
            "Agent: A former member's agent: Tighten the intro | Assistant: Arxtic for a former member: Arxtic for a former member fixed a date | " +
            "Person: A former member: A former member suggested changes to 2 blocks | Person: Bob: Bob suggested changes to 1 block");
        (await database.TextAsync("SELECT string_agg(title, ',') FROM notifications")).Should().Be("Intro: inputs changed");
        (await database.ScalarAsync("SELECT count(*) FROM \"OutsideAccounts\"")).Should().Be(0);
        google.Revocations.Order().Should().Equal("refresh-personal", "refresh-team");
        (await ErasureCoverage.LeftoversOfPersonAsync(database, adaId)).Should().BeEmpty();
        (await ErasureCoverage.LeftoversOfWorkspaceAsync(database, personalId, rowGone: true)).Should().BeEmpty();
        (await bob.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents")).EnumerateArray()
            .Select(d => d.GetProperty("title").GetString()).Should().Equal("Ours");
    }

    [PostgresFact]
    public async Task ADeletedAccount_TakesTheChangesWaitingItsAgentLeftInTeamSections_AndLeavesOtherAgentsAndRuns()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(new FakeCollabClient
                {
                    OnCreate = (id, _) => database.ExecuteAsync(
                        $"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
                });
            },
            inMemoryUsers: false);
        var ada = OidcTestTokens.Client(factory, OidcTestTokens.Token("user|ada", $"[{Personal},{Team("owner")}]", name: "Ada"));
        var ours = await CreateDocumentAsync(ada, "acme", "Ours");
        foreach (var (sub, name) in new[] { ("user|bob", "Bob"), ("user|carol", "Carol") })
            (await OidcTestTokens.Client(factory, OidcTestTokens.Token(sub, $"[{Team("member")}]", name: name)).GetAsync("/api/workspaces"))
                .EnsureSuccessStatusCode();
        var adaId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|ada'"))!);
        var bobId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|bob'"))!);
        var carolId = Guid.Parse((await database.TextAsync("SELECT \"Id\"::text FROM \"Users\" WHERE \"Sub\" = 'user|carol'"))!);
        const string AdasAgent = "Claude (Ada's agent)", CarolsAgent = "Claude (Carol's agent)";

        // Bob's sections in Ada's team document, so Bob is told when an agent suggests in them (and Ada, its creator).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>();
            var notifier = scope.ServiceProvider.GetRequiredService<SectionNotifier>();
            var document = (await scope.ServiceProvider.GetRequiredService<IDocumentRepository>().GetByIdAsync(ours))!;
            var sections = new Dictionary<string, LiveSection>();
            foreach (var title in new[] { "Starter", "Pro", "Team", "Enterprise", "Free", "Seats" })
            {
                var created = new LiveSection(document.Id, document.WorkspaceId, title, "Keep it current", LiveSectionMode.KeepCurrent,
                    ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, bobId, DateTime.UtcNow, DateTime.UtcNow);
                db.Sections.Add(created);
                sections[title] = created;
            }
            await db.SaveChangesAsync();

            async Task SuggestAsync(string section, Guid person, string agent, string summary)
            {
                var suggestion = Suggestion.ForAuthor(Guid.NewGuid(), document.WorkspaceId, document.Id, sections[section].Id,
                    SuggestionAuthorKind.Agent, person, agent, summary, [], DateTime.UtcNow);
                db.Suggestions.Add(suggestion);
                await db.SaveChangesAsync();
                await notifier.ChangesWaitingAsync(sections[section], document, suggestion, CancellationToken.None);
            }

            await SuggestAsync("Starter", adaId, AdasAgent, "Starter went up");
            await SuggestAsync("Pro", adaId, AdasAgent, "Pro went up");
            await SuggestAsync("Team", adaId, AdasAgent, "");
            // Refreshed by Carol's agent, or by the section's own run: the words are theirs now.
            await SuggestAsync("Enterprise", adaId, AdasAgent, "Enterprise went up");
            await SuggestAsync("Enterprise", carolId, CarolsAgent, "Enterprise went down");
            await SuggestAsync("Free", adaId, AdasAgent, "Free went away");
            await notifier.ChangesWaitingAsync(sections["Free"], document, "Free is back", CancellationToken.None);
            await SuggestAsync("Seats", carolId, CarolsAgent, "Seats went up");
        }

        Task<string?> BobsInbox() => database.TextAsync($"""
            SELECT string_agg(coalesce(u."Name", 'Nobody') || ': ' || n.title || ' (' || n.body || ')', ' | ' ORDER BY s.title)
            FROM notifications n JOIN live_sections s ON s.id = n.section_id LEFT JOIN "Users" u ON u."Id" = n.actor_user_id
            WHERE n.kind = 'ChangesWaiting' AND n.user_id = '{bobId}'
            """);
        (await BobsInbox()).Should().Be(
            "Carol: Claude (Carol's agent) suggested changes to Enterprise (Enterprise went down) | " +
            "Nobody: Changes waiting for review in Free (Free is back) | " +
            "Ada: Claude (Ada's agent) suggested changes to Pro (Pro went up) | " +
            "Carol: Claude (Carol's agent) suggested changes to Seats (Seats went up) | " +
            "Ada: Claude (Ada's agent) suggested changes to Starter (Starter went up) | " +
            "Ada: Claude (Ada's agent) suggested changes to Team ()",
            "each agent's notification records its person; the section's run records nobody");

        await EraseAsync(factory, database, "user|ada");

        (await BobsInbox()).Should().Be(
            "Carol: Claude (Carol's agent) suggested changes to Enterprise (Enterprise went down) | " +
            "Nobody: Changes waiting for review in Free (Free is back) | " +
            "Carol: Claude (Carol's agent) suggested changes to Seats (Seats went up)",
            "what Ada's agent left goes; Carol's agent's and the run's stay");
        (await ErasureCoverage.LeftoversOfPersonAsync(database, adaId)).Should().BeEmpty();
    }

    private static async Task<Guid> CreateDocumentAsync(HttpClient client, string slug, string title)
    {
        var project = (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name = $"{title} project" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>As the shared worker does it: first their sign-in is refused, then they are erased.</summary>
    private static async Task EraseAsync(ArxticApiFactory factory, TemporaryDatabase database, string sub)
    {
        await database.ExecuteAsync($"""
            INSERT INTO "DeletedAccounts" ("Subject", "EventId", "DeletedAt", "RecordedAt")
            VALUES ('{sub}', 1, now(), now()) ON CONFLICT DO NOTHING
            """);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAccountEraser>().EraseAsync(sub, CancellationToken.None);
    }
}
