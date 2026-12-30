using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Infrastructure.Documents;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Documents on a real, freshly migrated (or upgraded) database, the collab service faked by a client that writes
/// the rows the real one would. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresDocumentsApiTests
{
    [PostgresFact]
    public async Task Documents_AreScopedToTheirWorkspace_AndDeletedWithEverythingTheyOwn()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var bob = factory.SignedIn("user|bob", "Bob", TestWorkspaces.PersonalEntry("bob"));

        var project = await CreateProjectAsync(alice, "acme", "Roadmap");

        var created = await alice.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Pricing", content = new { markdown = "Starter is $12" } });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await database.ScalarAsync($"SELECT count(*) FROM document_states WHERE document_id = '{id}'")).Should().Be(1);

        // The projection the collab service wrote shows in the list.
        var list = await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents");
        list.GetArrayLength().Should().Be(1);
        list[0].GetProperty("liveSectionCount").GetInt32().Should().Be(2);
        list[0].GetProperty("lastEditedBy").GetProperty("name").GetString().Should().Be("Alice");

        // The most recently edited first: COALESCE(last_edited_at, updated_at), which the collab service moves.
        var second = await alice.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Roadmap" });
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents"))[0].GetProperty("id").GetGuid().Should().Be(secondId);
        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = now() + interval '1 minute' WHERE id = '{id}'");
        (await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents"))[0].GetProperty("id").GetGuid().Should().Be(id);
        await database.ExecuteAsync($"UPDATE documents SET last_edited_at = NULL, updated_at = now() + interval '2 minutes' WHERE id = '{secondId}'");
        (await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents"))[0].GetProperty("id").GetGuid()
            .Should().Be(secondId, "without a last edit, the update time counts");
        (await alice.DeleteAsync($"/api/workspaces/acme/documents/{secondId}")).EnsureSuccessStatusCode();
        (await alice.DeleteAsync($"/api/workspaces/acme/documents/{secondId}?permanent=true")).EnsureSuccessStatusCode();

        // Bob isn't in acme: not found through acme, nor through his own workspace.
        (await bob.GetAsync($"/api/workspaces/acme/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await bob.GetAsync($"/api/workspaces/bob/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await bob.DeleteAsync($"/api/workspaces/bob/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await bob.GetFromJsonAsync<JsonElement>($"/api/workspaces/bob/documents")).GetArrayLength().Should().Be(0);

        // Trash, then delete for good: state, projection, versions and files go with it.
        await database.ExecuteAsync($"""
            INSERT INTO document_files (id, workspace_id, document_id, name, content_type, size_bytes, bytes, created_by_user_id, created_at)
            SELECT gen_random_uuid(), workspace_id, id, 'chart.png', 'image/png', 3, '\x010203', created_by_user_id, now() FROM documents WHERE id = '{id}';
            """);
        (await alice.DeleteAsync($"/api/workspaces/acme/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await database.TextAsync($"SELECT deleted_at IS NOT NULL FROM documents WHERE id = '{id}'")).Should().Be("True");
        (await alice.GetFromJsonAsync<JsonElement>("/api/workspaces/acme/documents?deleted=true")).GetArrayLength().Should().Be(1);
        (await alice.DeleteAsync($"/api/workspaces/acme/documents/{id}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var table in new[] { "documents", "document_states", "document_projections", "document_versions", "document_files" })
            (await database.ScalarAsync($"SELECT count(*) FROM {table}")).Should().Be(0, $"{table} is emptied");
        collab.Calls.Should().Contain([$"disconnect {id}", $"delete {id}"]);
    }

    [PostgresFact]
    public async Task AConcurrentRename_CannotReplaceTheTitleBetweenReadingAndSaving()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, "acme", "Notes");
        var created = await client.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Draft" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        // The access check loaded the document in one request before the other rename committed.
        await using var stale = factory.Services.CreateAsyncScope();
        var repo = stale.ServiceProvider.GetRequiredService<Arxtic.Domain.Documents.IDocumentRepository>();
        (await repo.GetByIdAsync(id))!.Title.Should().Be("Draft");
        var url = $"/api/workspaces/acme/documents/{id}";
        (await client.PutAsJsonAsync(url, new { title = "Published", previousTitle = "Draft" })).EnsureSuccessStatusCode();

        var handler = ActivatorUtilities.CreateInstance<UpdateDocumentCommandHandler>(stale.ServiceProvider);
        var rename = new UpdateDocumentCommand("user|alice", "acme", id, "My edit", null, null, PreviousTitle: "Draft");
        var conflict = await FluentActions.Awaiting(() => handler.Handle(rename, default)).Should().ThrowAsync<DocumentChangedException>();
        conflict.Which.Extensions!["current"].Should().Be("Published");
        (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("title").GetString().Should().Be("Published");
    }

    [PostgresFact]
    public async Task AHeaderSaveWithALostCommitAcknowledgement_IsCheckedWithoutReplayingTheEdit()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        var document = new Arxtic.Domain.Documents.Document(Guid.NewGuid(), Guid.NewGuid(), "Draft", Guid.NewGuid());
        var interceptor = new LostAcknowledgement();
        var options = new DbContextOptionsBuilder<DocumentsDbContext>()
            .UseNpgsql(database.ConnectionString, pg => pg.EnableRetryOnFailure(1))
            .AddInterceptors(interceptor).Options;
        await using var db = new DocumentsDbContext(options);
        var repo = new DocumentRepository(db, NullLogger<DocumentRepository>.Instance);
        await repo.AddAsync(document);
        await repo.SaveChangesAsync();

        var edits = 0;
        interceptor.AfterCommit = () => Task.CompletedTask;
        await repo.UpdateHeaderAsync(document, () =>
        {
            edits++;
            document.Title.Should().Be("Draft");
            document.Rename("First");
        });
        edits.Should().Be(1);

        interceptor.AfterCommit = () => database.ExecuteAsync($"UPDATE documents SET title = 'Newer' WHERE id = '{document.Id}'");
        await FluentActions.Awaiting(() => repo.UpdateHeaderAsync(document, () => document.Rename("Second")))
            .Should().ThrowAsync<Application.Common.ConflictException>();
        (await database.TextAsync($"SELECT title FROM documents WHERE id = '{document.Id}'")).Should().Be("Newer");
    }

    private sealed class LostAcknowledgement : DbTransactionInterceptor
    {
        public Func<Task>? AfterCommit { get; set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (AfterCommit is not { } callback)
                return;
            AfterCommit = null;
            await callback();
            throw new TimeoutException("The commit acknowledgement was lost.");
        }
    }

    [PostgresFact]
    public async Task APageOfDocuments_GoesOnAfterItsLastOne_AlsoWhenOneMovesUpMeanwhile()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, "acme", "Notes");
        foreach (var title in new[] { "Fourth", "Third", "Second", "First" })
            (await client.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title })).EnsureSuccessStatusCode();
        // "Second" and "Third" were edited at the same moment.
        await database.ExecuteAsync("UPDATE documents SET last_edited_at = CASE title WHEN 'First' THEN now() WHEN 'Fourth' THEN now() - interval '2 hours' ELSE date_trunc('hour', now() - interval '1 hour') END");
        await using var scope = factory.Services.CreateAsyncScope();
        var documents = scope.ServiceProvider.GetRequiredService<Arxtic.Domain.Documents.IDocumentRepository>();
        var query = new Arxtic.Domain.Documents.DocumentListQuery(
            Guid.Parse((await database.TextAsync("SELECT workspace_id::text FROM documents LIMIT 1"))!), null, null, Trashed: false, Hidden: []);

        var first = await documents.ListPageAsync(query, cursor: null, limit: 2);
        await database.ExecuteAsync("UPDATE documents SET last_edited_at = now() WHERE title = 'Fourth'");
        var second = await documents.ListPageAsync(query, first.NextCursor, limit: 2);

        first.Items.Select(d => d.Title).Should().HaveCount(2).And.StartWith("First");
        second.Items.Select(d => d.Title).Should().ContainSingle("the document that moved up is on the first page now")
            .Which.Should().Be(first.Items[1].Title == "Second" ? "Third" : "Second");
        second.NextCursor.Should().BeNull();
    }

    [PostgresFact]
    public async Task PermanentDelete_ClaimsTrashBeforeUnload_AndBlocksConcurrentRestore()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Notes");
        var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title = "Record" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var url = $"/api/workspaces/{slug}/documents/{id}";
        (await client.DeleteAsync(url)).EnsureSuccessStatusCode();

        // A purge which loaded this trash event must not claim a restored row, even if trashed again.
        await using (var stale = factory.Services.CreateAsyncScope())
        {
            var repo = stale.ServiceProvider.GetRequiredService<Arxtic.Domain.Documents.IDocumentRepository>();
            var document = await repo.GetByIdAsync(id);
            (await client.PostAsync(url + "/restore-from-trash", null)).EnsureSuccessStatusCode();
            document!.BeginPurge(DateTime.UtcNow);
            await FluentActions.Awaiting(() => repo.SaveChangesAsync()).Should().ThrowAsync<Application.Common.ConflictException>();
            (await database.ScalarAsync($"SELECT count(*) FROM document_states WHERE document_id = '{id}'")).Should().Be(1);
            (await client.DeleteAsync(url)).EnsureSuccessStatusCode();
        }
        var unloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collab.OnDelete = _ => { unloading.SetResult(); return resume.Task; };
        var deleting = client.DeleteAsync(url + "?permanent=true");
        try
        {
            await unloading.Task.WaitAsync(TimeSpan.FromSeconds(20));
            (await client.PostAsync(url + "/restore-from-trash", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        finally
        {
            resume.SetResult();
        }
        (await deleting).EnsureSuccessStatusCode();
        (await database.ScalarAsync($"SELECT count(*) FROM documents WHERE id = '{id}'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task TheSweep_DeletesWhatWasInTheTrashFor30Days_AndFinishesAStalledPurge_OnceItsGraceHasPassed()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = SqlWritingCollab(database);
        await using var factory = Factory(database, collab);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Notes");
        var ids = new List<Guid>();
        foreach (var title in new[] { "Stalled", "Recent", "Trashed long ago", "Can be restored" })
        {
            var created = await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            (await client.DeleteAsync($"/api/workspaces/{slug}/documents/{id}")).EnsureSuccessStatusCode();
            ids.Add(id);
        }
        // Two claimed for permanent deletion, as a request that stopped after its claim leaves them.
        await database.ExecuteAsync($"UPDATE documents SET deleted_at = now() - interval '31 days' WHERE id = '{ids[0]}'");
        async Task<Guid?> ClaimAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var now = DateTime.UtcNow;
            return await scope.ServiceProvider.GetRequiredService<Arxtic.Domain.Documents.IDocumentRepository>()
                .ClaimPurgeDueAsync(now, now.AddDays(-30), now.AddMinutes(-10));
        }
        var claims = await Task.WhenAll(ClaimAsync(), ClaimAsync());
        claims.Should().BeEquivalentTo(new Guid?[] { ids[0], null });

        await database.ExecuteAsync($"UPDATE documents SET purging = true, updated_at = now() - interval '11 minutes' WHERE id = '{ids[0]}'");
        await database.ExecuteAsync($"UPDATE documents SET purging = true, updated_at = now() WHERE id = '{ids[1]}'");
        await database.ExecuteAsync($"UPDATE documents SET deleted_at = now() - interval '30 days 1 minute' WHERE id = '{ids[2]}'");
        await database.ExecuteAsync($"UPDATE documents SET deleted_at = now() - interval '29 days' WHERE id = '{ids[3]}'");

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>()
                .OfType<Arxtic.Application.Documents.DocumentPurgeSweep>().Single().SweepAsync(CancellationToken.None);

        (await database.ScalarAsync($"SELECT count(*) FROM documents WHERE id = '{ids[0]}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM documents WHERE id = '{ids[1]}'")).Should().Be(1, "its purge may still be running");
        (await database.ScalarAsync($"SELECT count(*) FROM documents WHERE id = '{ids[2]}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM documents WHERE id = '{ids[3]}'")).Should().Be(1);
        collab.Calls.Should().Contain([$"delete {ids[0]}", $"delete {ids[2]}"]);
    }

    [PostgresFact]
    public async Task TitleSearch_TreatsWildcardsAsText()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Notes");
        foreach (var title in new[] { "100% done", "1000 done", "snake_case notes", "snakeXcase notes" })
            (await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title })).EnsureSuccessStatusCode();

        async Task<IEnumerable<string>> Titles(string q) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents?q={Uri.EscapeDataString(q)}"))
            .EnumerateArray().Select(d => d.GetProperty("title").GetString()!);

        (await Titles("0%")).Should().Equal("100% done");
        (await Titles("e_c")).Should().Equal("snake_case notes");
        (await Titles("DONE")).Should().BeEquivalentTo("100% done", "1000 done");
        (await Titles(@"\")).Should().BeEmpty();
    }

    [PostgresFact]
    public async Task TheList_TakesALimit_KeepingTheMostRecentlyEdited()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Factory(database, SqlWritingCollab(database));
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await CreateProjectAsync(client, slug, "Notes");
        foreach (var title in new[] { "First", "Second", "Third" })
            (await client.PostAsJsonAsync($"/api/workspaces/{slug}/documents", new { projectId = project, title })).EnsureSuccessStatusCode();

        async Task<IEnumerable<string>> Titles(string query) =>
            (await client.GetFromJsonAsync<JsonElement>($"/api/workspaces/{slug}/documents?{query}"))
            .EnumerateArray().Select(d => d.GetProperty("title").GetString()!);

        (await Titles("")).Should().Equal("Third", "Second", "First");
        (await Titles("limit=2")).Should().Equal("Third", "Second");
        (await Titles("limit=1&q=i")).Should().Equal(["Third"], "the limit applies after the search");
        foreach (var bad in new[] { "0", "201", "-1" })
            (await client.GetAsync($"/api/workspaces/{slug}/documents?limit={bad}")).StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
    }

    /// <summary>Writes what the collab service writes on create: the state, a projection with two live sections, and version 1.</summary>
    private static FakeCollabClient SqlWritingCollab(TemporaryDatabase database) => new()
    {
        OnCreate = (id, projection) => database.ExecuteAsync($$"""
            INSERT INTO document_states (document_id, state, updated_at) VALUES ('{{id}}', '\x00', now());
            INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
            VALUES ('{{id}}', 'hash', '{{JsonSerializer.Serialize(projection, new JsonSerializerOptions(JsonSerializerDefaults.Web))}}', 'm', 'p',
                    to_tsvector('simple', 'p'), ARRAY[gen_random_uuid(), gen_random_uuid()], {{projection.WordCount}}, now());
            INSERT INTO document_versions (id, document_id, number, state, content, markdown, reason, editor_user_ids, created_at)
            VALUES (gen_random_uuid(), '{{id}}', 1, '\x00', '{"type":"doc"}', 'm', 'Created', '{}', now());
            """)
    };

    private static ArxticApiFactory Factory(TemporaryDatabase database, ICollabClient collab) =>
        new(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            services => services.AddSingleton(collab),
            inMemoryUsers: false);

    private static async Task<Guid> CreateProjectAsync(HttpClient client, string slug, string name) =>
        (await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name })).Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("id").GetGuid();
}
