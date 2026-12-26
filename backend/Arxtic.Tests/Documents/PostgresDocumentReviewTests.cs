using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Document reviews on a real database (CONTRACTS C12.2): the reminder scan's SQL (the document's interval, else its
/// project's, else 90 days; trashed and unowned documents left out), each reminder recorded once even when two workers
/// sweep at the same time, which document's weekly check is due (C12.3), and the rows going with their document. Needs
/// <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresDocumentReviewTests
{
    [PostgresFact]
    public async Task TheSweep_FindsDueReviewsInSql_AndRemindsEachOwnerOncePerStage()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var project = await api.ProjectAsync("Roadmap");
        var neverVerified = await api.DocumentAsync(project, "Never verified");
        var verified = await api.DocumentAsync(project, "Verified");
        var ownInterval = await api.DocumentAsync(project, "Own interval");
        var trashed = await api.DocumentAsync(project, "Trashed");
        var unowned = await api.DocumentAsync(project, "Unowned");
        (await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/projects/{project}/review-settings", new { intervalDays = 30 })).EnsureSuccessStatusCode();
        foreach (var id in new[] { neverVerified, verified, trashed })
            await api.AssignAsync(id, api.BobId, null);
        await api.AssignAsync(ownInterval, api.BobId, 10);
        foreach (var id in new[] { verified, ownInterval, unowned })
            (await api.Bob.PostAsync($"/api/workspaces/acme/documents/{id}/review/verify", null)).EnsureSuccessStatusCode();
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{trashed}")).EnsureSuccessStatusCode();
        var now = DateTime.UtcNow;

        // Now only the document Bob owns and nobody verified is due; two workers at once remind him once.
        await Task.WhenAll(api.SweepAsync(now), api.SweepAsync(now));
        (await api.RemindersAsync()).Should().Equal($"Never verified:Due");
        (await database.ScalarAsync("SELECT count(*) FROM notifications WHERE kind = 'ReviewDue'")).Should().Be(1);

        // Eleven days on: the own interval of 10 days is due; the never-verified one became overdue.
        await api.SweepAsync(now.AddDays(11));
        (await api.RemindersAsync()).Should().Equal("Never verified:Overdue", "Own interval:Due");
        // Thirty-one days on: the project's 30 days. The unowned document is due too, with nobody to tell.
        await api.SweepAsync(now.AddDays(31));
        (await api.RemindersAsync()).Should().Equal("Never verified:Overdue", "Own interval:Overdue", "Verified:Due");
        (await database.ScalarAsync("SELECT count(*) FROM notifications WHERE kind = 'ReviewDue' AND user_id <> '" + api.BobId + "'")).Should().Be(0);
        await api.SweepAsync(now.AddDays(32));
        (await database.ScalarAsync("SELECT count(*) FROM notifications WHERE kind = 'ReviewDue'")).Should().Be(3, "one per document, refreshed");

        // Verifying starts a new due date and marks the reminder read; the trashed document never got one.
        (await api.Bob.PostAsJsonAsync($"/api/workspaces/acme/documents/{neverVerified}/review/verify", new { note = "All good" })).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM notifications WHERE document_id = '{neverVerified}' AND read_at IS NULL")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM document_reviews WHERE document_id = '{neverVerified}' AND reminded_due_at IS NULL")).Should().Be(1);
        (await database.ScalarAsync($"SELECT count(*) FROM notifications WHERE document_id = '{trashed}'")).Should().Be(0);

        // The rows go with their document.
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{trashed}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM document_reviews WHERE document_id = '{trashed}'")).Should().Be(0);
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{verified}")).EnsureSuccessStatusCode();
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{verified}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM document_verifications WHERE document_id = '{verified}'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task TheReview_ShowsInEveryList_AndChangedSinceVerifiedFollowsPeoplesEdits()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var project = await api.ProjectAsync("Roadmap");
        var id = await api.DocumentAsync(project, "Pricing");
        await api.AssignAsync(id, api.BobId, 14);

        var needs = await api.Bob.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/needs-review");
        needs.EnumerateArray().Single().GetProperty("review").GetProperty("state").GetString().Should().Be("Due");
        (await api.Bob.PostAsJsonAsync($"/api/workspaces/acme/documents/{id}/review/verify", new { note = "Checked" })).EnsureSuccessStatusCode();
        (await api.Bob.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/needs-review")).GetArrayLength().Should().Be(0);

        var listed = (await api.Alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents")).EnumerateArray().Single();
        var review = listed.GetProperty("review");
        review.GetProperty("state").GetString().Should().Be("Verified");
        review.GetProperty("owner").GetProperty("name").GetString().Should().Be("Bob");
        review.GetProperty("changedSinceVerified").GetBoolean().Should().BeFalse();

        // The collab service records a person's edit; a live section's apply doesn't move last_edited_at.
        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = now() + interval '1 minute' WHERE id = '{id}'");
        (await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{id}")).GetProperty("review")
            .GetProperty("changedSinceVerified").GetBoolean().Should().BeTrue();
        var detail = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{id}/review");
        detail.GetProperty("verifications").EnumerateArray().Single().GetProperty("note").GetString().Should().Be("Checked");
    }

    [PostgresFact]
    public async Task WeeklyChecks_AreDueOncePerWorkspace_WhenTheDocumentOrASourceChangedSinceTheLast()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var project = await api.ProjectAsync("Roadmap");
        var (first, second) = (await api.DocumentAsync(project, "First"), await api.DocumentAsync(project, "Second"));
        var now = DateTime.UtcNow;
        await database.ExecuteAsync("UPDATE documents SET last_edited_at = now() - interval '2 hours'");
        await api.WriteAsync(first, 12);
        (await api.CheckDueAsync(now)).Should().BeNull("the project has weekly checks off");

        var settings = $"/api/workspaces/acme/projects/{project}/review-settings";
        (await api.Alice.PutAsJsonAsync(settings, new { intervalDays = (int?)null, weeklyChecks = true })).EnsureSuccessStatusCode();
        (await api.CheckDueAsync(now)).Should().BeNull("there is no source to check against");
        var source = await api.SourceAsync(project);
        (await api.CheckDueAsync(now)).Should().BeNull("the source was never read");
        await database.ExecuteAsync("""UPDATE "Sources" SET "LastReadAtUtc" = now(), "LastChangedAt" = now()""");
        (await api.CheckDueAsync(now)).Should().Be(first, "the other document is empty");
        (await api.IsReadAsync(source)).Should().BeTrue("a check needs the source as it is today");

        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = now() WHERE id = '{first}'");
        (await api.CheckDueAsync(now)).Should().BeNull("someone is writing it");
        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = now() - interval '2 hours' WHERE id = '{first}'");

        // One at a time in a workspace, and one an hour.
        await api.WriteAsync(second, 5);
        await api.JobAsync(first, "Queued", now);
        (await api.CheckDueAsync(now.AddHours(3))).Should().BeNull("a check waits or runs");
        await api.EndJobAsync(first, "Done");
        (await api.CheckDueAsync(now.AddMinutes(50))).Should().BeNull("the last one was within the hour");
        (await api.CheckDueAsync(now.AddHours(2))).Should().Be(second, "the first was just checked");
        await api.JobAsync(second, "Failed", now);
        (await api.CheckDueAsync(now.AddHours(2))).Should().BeNull();
        (await api.CheckDueAsync(now.AddHours(25))).Should().Be(second, "a check that failed is made again the next day");
        await api.EndJobAsync(second, "Done");

        // A week later only what changed since.
        (await api.CheckDueAsync(now.AddDays(8))).Should().BeNull("nothing changed");
        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = '{now.AddDays(2):O}' WHERE id = '{second}'");
        (await api.CheckDueAsync(now.AddDays(6))).Should().BeNull("a week hasn't passed");
        (await api.CheckDueAsync(now.AddDays(8))).Should().Be(second);
        await api.WeeklySuggestionAsync(second);
        (await api.CheckDueAsync(now.AddDays(8))).Should().BeNull("the last check's corrections still wait");
        await database.ExecuteAsync("""UPDATE "Sources" SET "LastChangedAt" = now() + interval '3 days'""");
        (await api.CheckDueAsync(now.AddDays(8))).Should().Be(first, "a source changed");

        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{first}")).EnsureSuccessStatusCode();
        (await api.CheckDueAsync(now.AddDays(8))).Should().BeNull("it is in the trash");
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/documents/{first}?permanent=true")).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"""SELECT count(*) FROM "UpdateJobs" WHERE "TargetId" = '{first}'""")).Should().Be(0);
        (await api.Alice.PutAsJsonAsync(settings, new { intervalDays = (int?)null, weeklyChecks = false })).EnsureSuccessStatusCode();
        (await api.IsReadAsync(source)).Should().BeFalse("nothing reads it any more");
    }

    /// <summary>The API on the database with Alice (Owner of "Acme") and Bob (a Member).</summary>
    private sealed class Api : IAsyncDisposable
    {
        public required ArxticApiFactory Factory { get; init; }
        public required TemporaryDatabase Database { get; init; }
        public required HttpClient Alice { get; init; }
        public required HttpClient Bob { get; init; }
        public required Guid BobId { get; init; }

        public static async Task<Api> StartAsync(TemporaryDatabase database)
        {
            var collab = new FakeCollabClient
            {
                OnCreate = (id, _) => database.ExecuteAsync($"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
            };
            var factory = new ArxticApiFactory(
                new()
                {
                    ["ConnectionStrings:Database"] = database.ConnectionString,
                    ["Database:Migrate"] = "startup",
                    ["App:Role"] = "api"
                },
                services =>
                {
                    services.AddSingleton<ICollabClient>(collab);
                },
                inMemoryUsers: false);
            var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
            var bob = factory.SignedIn("user|bob", "Bob", TestWorkspaces.TeamEntry(role: "member"));
            foreach (var client in new[] { alice, bob })
                (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
            return new Api
            {
                Factory = factory,
                Database = database,
                Alice = alice,
                Bob = bob,
                BobId = Guid.Parse((await database.TextAsync("""SELECT "Id"::text FROM "Users" WHERE "Sub" = 'user|bob'"""))!)
            };
        }

        public async Task<Guid> ProjectAsync(string name) =>
            (await (await Alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name })).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetGuid();

        public async Task<Guid> DocumentAsync(Guid project, string title)
        {
            var created = await Alice.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public async Task AssignAsync(Guid document, Guid owner, int? intervalDays)
        {
            var response = await Alice.PutAsJsonAsync($"/api/workspaces/acme/documents/{document}/review", new { ownerUserId = owner, intervalDays });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        public async Task<Guid> SourceAsync(Guid project)
        {
            var created = await Alice.PostAsJsonAsync($"/api/workspaces/acme/projects/{project}/sources",
                new { name = "Pricing page", type = "WebPage", url = "https://acme.example/pricing" });
            created.EnsureSuccessStatusCode();
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        /// <summary>Gives the document a projection with that many words, as the collab service writes it.</summary>
        public Task WriteAsync(Guid document, int words) => Database.ExecuteAsync($$"""
            INSERT INTO document_projections (document_id, projection, plain_text, markdown, word_count, state_hash, section_ids, search_vector, updated_at)
            VALUES ('{{document}}', '{}', 'Text', 'Text', {{words}}, 'hash', '{}', '', now())
            ON CONFLICT (document_id) DO UPDATE SET word_count = excluded.word_count;
            """);

        public async Task JobAsync(Guid document, string status, DateTime at)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>()
                .EnqueueAsync(new UpdateJob(JobKind.CheckDocument, document, TriggerType.Schedule, at));
            await EndJobAsync(document, status);
        }

        public Task EndJobAsync(Guid document, string status) => Database.ExecuteAsync(
            $"""UPDATE "UpdateJobs" SET "Status" = '{status}', "CompletedAtUtc" = "CreatedAtUtc" WHERE "TargetId" = '{document}'""");

        /// <summary>A correction of a weekly check that waits.</summary>
        public async Task WeeklySuggestionAsync(Guid document)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var suggestions = scope.ServiceProvider.GetRequiredService<ISuggestionRepository>();
            var workspace = Guid.Parse((await Database.TextAsync($"SELECT workspace_id::text FROM documents WHERE id = '{document}'"))!);
            await suggestions.AddAsync(Suggestion.ForAuthor(Guid.NewGuid(), workspace, document, null, SuggestionAuthorKind.Agent, null, "Weekly check",
                "Prices rose.", [new SuggestionEditDraft("b1", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])], DateTime.UtcNow));
            await suggestions.SaveChangesAsync();
        }

        /// <summary>The document to check as of <paramref name="at"/>, or null.</summary>
        public async Task<Guid?> CheckDueAsync(DateTime at)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<IDocumentReviewRepository>().ListChecksDueAsync(at)).SingleOrDefault()?.DocumentId;
        }

        public async Task<bool> IsReadAsync(Guid source)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ILiveSectionRepository>().IsSourceReadAsync(source);
        }

        /// <summary>A reminder sweep as if it ran at <paramref name="at"/>.</summary>
        public async Task SweepAsync(DateTime at)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await ActivatorUtilities.CreateInstance<ReviewReminderSweep>(scope.ServiceProvider, new ManualTimeProvider(at)).SweepAsync(default);
        }

        /// <summary>The documents whose owner was reminded, with the last reminder's stage, by title.</summary>
        public async Task<IReadOnlyList<string>> RemindersAsync() =>
            (await Database.TextAsync("""
                SELECT string_agg(d.title || ':' || r.reminded_stage, ',' ORDER BY d.title)
                FROM document_reviews r JOIN documents d ON d.id = r.document_id WHERE r.reminded_stage IS NOT NULL
                """))?.Split(',') ?? [];

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }
}
