using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Usage;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Documents;

/// <summary>
/// Search by meaning (CONTRACTS C43.5) on a real database: what the sweep embeds and when, that a search finds it within
/// what the person may open, and that nothing is sent without AI in the plan. The stub's vectors count words, so
/// "similar" is most of the words here. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresRelatedDocumentsTests
{
    private const string Cancelling = "Customers may cancel within thirty days";
    private const string AsksToCancel = "cancel within thirty days please";

    [PostgresFact]
    public async Task ASearch_FindsWhatTheSweepEmbedded_WithinWhatThePersonMayOpen()
    {
        await using var app = await App.StartAsync();
        var contract = await app.DocumentAsync("Contract", Cancelling);
        await app.DocumentAsync("Office", "The kitchen closes at noon");
        var trashed = await app.DocumentAsync("Old contract", Cancelling);
        await app.TrashAsync(trashed);

        await app.SweepAsync(TimeSpan.Zero);
        app.Embeddings.Calls.Should().BeEmpty("somebody may still be typing");
        await app.SweepAsync();
        app.Embeddings.Calls.Select(c => c.Title).Should().BeEquivalentTo("Contract", "Office");
        await app.SweepAsync();
        app.Embeddings.Calls.Should().HaveCount(2, "nothing changed");

        (await app.SearchAsync(app.Alice, AsksToCancel, related: false)).Should().BeEmpty("no document has every word");
        var hit = (await app.SearchAsync(app.Alice, AsksToCancel)).Should().ContainSingle().Subject;
        hit.GetProperty("documentId").GetGuid().Should().Be(contract);
        hit.GetProperty("title").GetString().Should().Be("Contract");
        hit.GetProperty("snippetHtml").GetString().Should().Be(Cancelling);
        (await app.SearchAsync(app.Alice, "where do we park")).Should().BeEmpty();
        (await app.SearchAsync(app.Alice, AsksToCancel, filter: $"&projectId={Guid.NewGuid()}")).Should().BeEmpty();

        (await app.SearchAsync(app.Bob, AsksToCancel)).Should().ContainSingle();
        (await app.Alice.PutAsJsonAsync($"/api/workspaces/acme/documents/{contract}/restricted", new { restricted = true })).EnsureSuccessStatusCode();
        (await app.SearchAsync(app.Bob, AsksToCancel)).Should().BeEmpty("only people added to it may open it");
        (await app.SearchAsync(app.Alice, AsksToCancel)).Should().ContainSingle();

        await app.TrashAsync(contract);
        (await app.SearchAsync(app.Alice, AsksToCancel)).Should().BeEmpty();
        (await app.Alice.DeleteAsync($"/api/workspaces/acme/documents/{contract}?permanent=true")).EnsureSuccessStatusCode();
        (await app.CountAsync($"document_passages WHERE document_id = '{contract}'")).Should().Be(0);
        (await app.CountAsync($"document_embeddings WHERE document_id = '{contract}'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task OnlyWhatADocumentDidNotSayBefore_IsSent()
    {
        await using var app = await App.StartAsync();
        var first = string.Join(' ', Enumerable.Repeat("refunds", 200));
        var document = await app.DocumentAsync("Handbook", first, "Holidays are in August");
        await app.SweepAsync();
        app.Embeddings.Calls.Should().ContainSingle().Which.Inputs.Should().HaveCount(2);

        await app.WriteAsync(document, first, "Holidays are in July");
        await app.SweepAsync();
        app.Embeddings.Calls.Should().HaveCount(2);
        app.Embeddings.Calls[1].Inputs.Should().Equal("Holidays are in July");
        (await app.SearchAsync(app.Alice, "holidays in july")).Should().ContainSingle();

        // The vectors of two models can't be compared.
        app.Embeddings.Model = "another-model";
        (await app.SearchAsync(app.Alice, "holidays in july")).Should().BeEmpty();
        await app.SweepAsync();
        app.Embeddings.Calls.Should().Contain(c => c.Title == "Handbook" && c.Inputs.Count == 2, "everything again");
        (await app.SearchAsync(app.Alice, "holidays in july")).Should().ContainSingle();
    }

    [PostgresFact]
    public async Task AFailure_EndsTheRound_AndPutsTheDocumentOff()
    {
        await using var app = await App.StartAsync();
        await app.DocumentAsync("Older", "One");
        await app.DocumentAsync("Newer", "Two");
        app.Embeddings.Fail = true;

        await app.SweepAsync();
        app.Embeddings.Calls.Should().ContainSingle("the next document would most likely fail too").Which.Title.Should().Be("Newer");
        app.Embeddings.Fail = false;
        await app.SweepAsync(TimeSpan.FromMinutes(2));
        app.Embeddings.Calls.Skip(1).Select(c => c.Title).Should().Equal("Older");
        await app.SweepAsync(TimeSpan.FromMinutes(20));
        app.Embeddings.Calls.Skip(2).Select(c => c.Title).Should().Equal("Newer");
        (await app.CountAsync("document_embeddings WHERE retry_at IS NULL AND failures = 0")).Should().Be(2);
    }

    [PostgresFact]
    public async Task TwoWorkers_SendADocumentOnce_AndOneThatStoppedIsTakenOver()
    {
        await using var app = await App.StartAsync();
        await app.DocumentAsync("Contract", Cancelling);
        await app.DocumentAsync("Office", "The kitchen closes at noon");
        await Task.WhenAll(app.SweepAsync(), app.SweepAsync());
        app.Embeddings.Calls.Select(c => c.Title).Should().BeEquivalentTo("Contract", "Office");

        await app.DocumentAsync("Taken", "By a worker that stopped");
        await app.Database.ExecuteAsync("""
            INSERT INTO document_embeddings (document_id, model, dims, changed_at, failures, retry_at)
            SELECT id, 'm', 1, now(), 0, now() + interval '5 minutes' FROM documents WHERE title = 'Taken'
            """);
        await app.SweepAsync();
        app.Embeddings.Calls.Should().HaveCount(2);
        await app.SweepAsync(TimeSpan.FromMinutes(6));
        app.Embeddings.Calls.Should().HaveCount(3);
    }

    [PostgresFact]
    public async Task WithoutAiInThePlan_NothingIsSent()
    {
        await using var app = await App.StartAsync(TestWorkspaces.Without("ai"));
        await app.DocumentAsync("Contract", Cancelling);

        await app.SweepAsync();
        (await app.SearchAsync(app.Alice, AsksToCancel)).Should().BeEmpty();

        app.Embeddings.Calls.Should().BeEmpty();
        (await app.CountAsync("document_embeddings")).Should().Be(0);
    }

    [PostgresFact]
    public async Task WhoEditedLast_PaysForADocument_AndWhoSearches_ForTheSearch()
    {
        await using var app = await App.StartAsync();
        var document = await app.DocumentAsync("Contract", Cancelling);
        app.Usage.Refuse = true;
        await app.SweepAsync();
        app.Embeddings.Calls.Should().BeEmpty("there is no usage left");
        (await app.CountAsync("document_embeddings WHERE retry_at > now()")).Should().Be(1);

        app.Usage.Refuse = false;
        await app.SweepAsync();
        app.Embeddings.Calls.Should().BeEmpty("it was put off");
        await app.SweepAsync(TimeSpan.FromMinutes(20));
        var embedding = app.Usage.Reserved.Should().ContainSingle().Subject;
        embedding.AccountSub.Should().Be("user|alice");
        embedding.Operation.Should().StartWith($"document:{document}:");
        app.Usage.Committed.Should().Equal((embedding.Operation, 6m));

        (await app.SearchAsync(app.Bob, AsksToCancel)).Should().ContainSingle();
        app.Usage.Reserved[^1].AccountSub.Should().Be("user|bob");
        app.Usage.Committed.Should().HaveCount(2);
        app.Usage.Refuse = true;
        (await app.SearchAsync(app.Bob, "anything about cancelling within thirty days")).Should().BeEmpty();
        (await app.SearchAsync(app.Bob, "cancel thirty", related: false)).Should().ContainSingle("words cost nothing");
    }

    [PostgresFact]
    public async Task AWorkspacesDay_IsCapped()
    {
        await using var app = await App.StartAsync();
        await app.DocumentAsync("Contract", Cancelling);
        await app.CountCallsAsync(ModelCallCaps.SearchCap - 1);
        await app.SweepAsync();
        app.Embeddings.Calls.Should().ContainSingle();

        await app.DocumentAsync("Office", "The kitchen closes at noon");
        await app.SweepAsync();
        app.Embeddings.Calls.Should().ContainSingle("the day's calls are used");
        await app.SweepAsync(TimeSpan.FromDays(1));
        app.Embeddings.Calls.Should().HaveCount(2);
    }

    [PostgresFact]
    public async Task ConcurrentWorkers_CannotBothTakeTheLastCall()
    {
        await using var app = await App.StartAsync();
        var workspace = Guid.NewGuid();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        async Task<bool> TryCountAsync()
        {
            await using var scope = app.Factory.Services.CreateAsyncScope();
            var calls = scope.ServiceProvider.GetRequiredService<IModelCallCounter>();
            return await calls.TryAddAsync(workspace, ModelCaller.Search, day, 1, default);
        }

        var results = await Task.WhenAll(TryCountAsync(), TryCountAsync());
        results.Should().ContainSingle(counted => counted);
        (await app.Database.ScalarAsync($"SELECT calls FROM model_call_counts WHERE workspace_id = '{workspace}'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task AMultiBatchDocument_CannotExceedTheDaysRemainingCalls()
    {
        await using var app = await App.StartAsync();
        var paragraphs = Enumerable.Range(0, IEmbeddingClient.MaxInputs + 1)
            .Select(i => $"{i} {new string('a', DocumentPassages.TargetChars)}").ToArray();
        await app.DocumentAsync("Handbook", paragraphs);
        await app.CountCallsAsync(ModelCallCaps.SearchCap - 1);
        await app.SweepAsync();
        app.Embeddings.Calls.Count.Should().BeLessThanOrEqualTo(1);
        app.Usage.Committed.Should().BeEmpty("a partial index isn't used");

        var before = app.Embeddings.Calls.Count;
        await app.SweepAsync(TimeSpan.FromDays(1));
        app.Embeddings.Calls.Should().HaveCount(before + 2);
        app.Usage.Committed.Should().ContainSingle();
    }

    private sealed class App : IAsyncDisposable
    {
        public required TemporaryDatabase Database { get; init; }
        public required ArxticApiFactory Factory { get; init; }
        public required StubEmbeddingClient Embeddings { get; init; }
        public required RecordingUsageMeter Usage { get; init; }
        private Guid Project { get; set; }
        public HttpClient Alice { get; private set; } = null!;
        public HttpClient Bob { get; private set; } = null!;

        public static async Task<App> StartAsync(string plan = TestWorkspaces.Everything)
        {
            var database = TemporaryDatabase.Create();
            var embeddings = new StubEmbeddingClient();
            var usage = new RecordingUsageMeter();
            var collab = new FakeCollabClient
            {
                OnCreate = (id, _) => database.ExecuteAsync($"INSERT INTO document_states (document_id, state, updated_at) VALUES ('{id}', '\\x00', now());")
            };
            var app = new App
            {
                Database = database,
                Embeddings = embeddings,
                Usage = usage,
                Factory = new ArxticApiFactory(
                    new()
                    {
                        ["ConnectionStrings:Database"] = database.ConnectionString, ["Database:Migrate"] = "startup", ["App:Role"] = "api",
                        ["Ai:Provider"] = "openai", ["Ai:BaseUrl"] = "http://stub-model:8080/v1", ["Ai:Model"] = "e2e-arxtic",
                        ["Retrieval:Enabled"] = "true", ["Retrieval:Model"] = StubEmbeddingClient.ModelName
                    },
                    services =>
                    {
                        services.AddSingleton<ICollabClient>(collab);
                        services.AddSingleton<IEmbeddingClient>(embeddings);
                        services.AddSingleton<IUsageMeter>(usage);
                    },
                    inMemoryUsers: false)
            };
            app.Alice = app.Factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry(plan: plan));
            app.Bob = app.Factory.SignedIn("user|bob", "Bob", TestWorkspaces.TeamEntry(role: "member", plan: plan));
            foreach (var client in new[] { app.Alice, app.Bob })
                (await client.GetAsync("/api/workspaces")).EnsureSuccessStatusCode();
            app.Project = await IdAsync(await app.Alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Notes" }));
            return app;
        }

        public async Task<Guid> DocumentAsync(string title, params string[] paragraphs)
        {
            var id = await IdAsync(await Alice.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = Project, title }));
            await WriteAsync(id, paragraphs);
            return id;
        }

        /// <summary>Writes the document's projection, as the collab service does on a store.</summary>
        public Task WriteAsync(Guid document, params string[] paragraphs)
        {
            var projection = JsonSerializer.Serialize(new
            {
                v = 1,
                blocks = paragraphs.Select((text, i) => new { id = $"b{i}", type = "paragraph", text, markdown = text, hash = "h" })
            });
            return Database.ExecuteAsync($$"""
                INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
                VALUES ('{{document}}', 'h', '{{projection}}', '', '', to_tsvector('simple', '{{string.Join(' ', paragraphs)}}'), '{}', 0, clock_timestamp())
                ON CONFLICT (document_id) DO UPDATE SET projection = EXCLUDED.projection, updated_at = EXCLUDED.updated_at;
                """);
        }

        public async Task TrashAsync(Guid document) =>
            (await Alice.DeleteAsync($"/api/workspaces/acme/documents/{document}")).EnsureSuccessStatusCode();

        /// <summary>A round of the sweep as if it ran this much later, a minute if nothing is said.</summary>
        public async Task SweepAsync(TimeSpan? later = null)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var time = new ManualTimeProvider(DateTime.UtcNow + (later ?? TimeSpan.FromMinutes(1)));
            var calls = ActivatorUtilities.CreateInstance<ModelCallCaps>(scope.ServiceProvider, time);
            await ActivatorUtilities.CreateInstance<DocumentEmbeddingSweep>(scope.ServiceProvider, time, calls).SweepAsync(default);
        }

        public Task CountCallsAsync(int calls) => Database.ExecuteAsync($"""
            INSERT INTO model_call_counts (workspace_id, caller, day, calls)
            SELECT DISTINCT workspace_id, '{ModelCaller.Search}', (now() AT TIME ZONE 'utc')::date, {calls} FROM documents
            """);

        public async Task<List<JsonElement>> SearchAsync(HttpClient who, string query, bool related = true, string filter = "") =>
            (await who.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/search?q={Uri.EscapeDataString(query)}{(related ? "&related=true" : "")}{filter}"))
            .GetProperty("hits").EnumerateArray().ToList();

        public Task<long> CountAsync(string from) => Database.ScalarAsync($"SELECT count(*) FROM {from}");

        private static async Task<Guid> IdAsync(HttpResponseMessage response)
        {
            response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await Database.DisposeAsync();
        }
    }
}
