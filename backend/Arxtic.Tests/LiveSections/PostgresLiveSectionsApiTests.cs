using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Infrastructure.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// Live sections through the API and the worker on PostgreSQL, where the concurrency tokens and transactions are
/// real (CONTRACTS C11): a CheckSource retry after a failure between storing the
/// snapshot and marking still marks; a create that the placement sweep races still answers 201 with its first fill; a
/// client-inserted node that syncs after 10 minutes finds its section; resuming stays within the limit; job loops
/// that race to recover a stuck job or claim the same job never fail a cycle; a person's settings save or delete that
/// a run races applies to the section as stored then.
/// </summary>
public sealed class PostgresLiveSectionsApiTests
{
    [PostgresFact]
    public async Task ACheckThatFailsAfterStoringTheSnapshot_MarksTheReadersWhenItIsRetried()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var source = await api.SourceAsync("Pricing", "Starter $12");
        var section = await api.NewSectionAsync(source);
        await database.ExecuteAsync("""DELETE FROM "UpdateJobs" """);
        await api.RunCheckAsync(new UpdateJob(JobKind.CheckSource, source, TriggerType.Schedule, DateTime.UtcNow));
        // A run took the change.
        await database.ExecuteAsync($"UPDATE live_sections SET inputs_changed_at = NULL, inputs_changed_by = NULL, due_at = NULL WHERE id = '{section}'");

        // New content, and the save that marks the sections fails once (a crash, a database blip).
        await database.ExecuteAsync($"""UPDATE "Sources" SET "ConnectionConfig" = '{"{"}"content":"Starter $15"{"}"}' WHERE "Id" = '{source}'""");
        await database.ExecuteAsync("""
            CREATE SEQUENCE fail_once;
            CREATE FUNCTION fail_once() RETURNS trigger AS $$
            BEGIN IF nextval('fail_once') = 1 THEN RAISE EXCEPTION 'failure after the snapshot was stored'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql;
            CREATE TRIGGER fail_once BEFORE UPDATE ON live_sections FOR EACH ROW EXECUTE FUNCTION fail_once();
            """);
        var job = new UpdateJob(JobKind.CheckSource, source, TriggerType.Schedule, DateTime.UtcNow);
        await FluentActions.Invoking(() => api.RunCheckAsync(job)).Should().ThrowAsync<Exception>();
        (await database.TextAsync($"SELECT coalesce(inputs_changed_at::text, 'null') FROM live_sections WHERE id = '{section}'")).Should().Be("null");

        await api.RunCheckAsync(job); // the processor's retry: the check finds nothing new now

        (await database.TextAsync($"SELECT coalesce(inputs_changed_by, 'null') FROM live_sections WHERE id = '{section}'")).Should().Be("SourceChange");
        var latest = await database.TextAsync($"SELECT id::text FROM source_snapshots WHERE source_id = '{source}' AND status = 'Succeeded' ORDER BY fetched_at DESC LIMIT 1");
        (await database.TextAsync($"SELECT last_seen_snapshot_id::text FROM live_section_inputs WHERE section_id = '{section}'")).Should().Be(latest);

        // Seen now: another check of the same content marks nothing.
        await database.ExecuteAsync($"UPDATE live_sections SET inputs_changed_at = NULL, inputs_changed_by = NULL, due_at = NULL WHERE id = '{section}'");
        await api.RunCheckAsync(new UpdateJob(JobKind.CheckSource, source, TriggerType.Schedule, DateTime.UtcNow));
        (await database.TextAsync($"SELECT coalesce(inputs_changed_at::text, 'null') FROM live_sections WHERE id = '{section}'")).Should().Be("null");
    }

    [PostgresFact]
    public async Task EditingAManualSource_MakesAWatchSectionThatReadsItStale()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var source = await api.SourceAsync("Pricing", "Starter $12");
        var created = await api.Alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{api.Document}/sections",
            new { title = "Compare", mode = "Watch", inputs = new[] { new { kind = "Source", sourceId = source } } });
        created.EnsureSuccessStatusCode();
        var section = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await api.WorkAsync(); // the first fill notes what it reads

        var edit = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/projects/{api.Project}/sources/{source}",
            new { name = "Pricing", connectionConfig = JsonSerializer.Serialize(new { content = "Starter $15" }) });
        edit.EnsureSuccessStatusCode();
        await database.ExecuteAsync("UPDATE live_sections SET due_at = now() WHERE inputs_changed_at IS NOT NULL");
        await api.WorkAsync(); // the source sweep checks it, the check marks the section, the rhythm sweep runs it
        await database.ExecuteAsync("UPDATE live_sections SET due_at = now() WHERE inputs_changed_at IS NOT NULL");
        await api.WorkAsync();

        var view = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{section}");
        view.GetProperty("state").GetString().Should().Be("Stale");
        view.GetProperty("stateReason").GetString().Should().Contain("Pricing changed");
    }

    [PostgresFact]
    public async Task TwoWritersOfOneSuggestion_CantBothWin()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var section = await api.NewSectionAsync();
        var id = Guid.NewGuid();
        await using (var scope = api.Factory.Services.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>();
            var workspace = await database.TextAsync($"SELECT workspace_id::text FROM live_sections WHERE id = '{section}'") ?? "";
            var suggestion = Arxtic.Domain.LiveSections.Suggestion.ForSectionRun(id, Guid.Parse(workspace), api.Document, section, Guid.NewGuid(), "S", "Prices rose.",
                [new Arxtic.Domain.LiveSections.SuggestionEditDraft("b1", "replace", "x", Arxtic.Domain.LiveSections.SuggestionEditVerdict.Ok, [], [])], DateTime.UtcNow);
            suggestion.RecordPatch([0], false, [0], new Dictionary<int, string>(), ["b1"], DateTime.UtcNow);
            await repository.AddAsync(suggestion);
            await repository.SaveChangesAsync();
        }

        await using var first = api.Factory.Services.CreateAsyncScope();
        await using var second = api.Factory.Services.CreateAsyncScope();
        var mine = await first.ServiceProvider.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>().GetByIdAsync(id);
        var theirs = await second.ServiceProvider.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>().GetByIdAsync(id);
        theirs!.ResolveBlocks(accept: true, ["b1"], [], Guid.NewGuid(), DateTime.UtcNow);
        await second.ServiceProvider.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>().SaveChangesAsync();

        mine!.Orphan(DateTime.UtcNow);
        await FluentActions.Invoking(() => first.ServiceProvider.GetRequiredService<Arxtic.Domain.LiveSections.ISuggestionRepository>().SaveChangesAsync())
            .Should().ThrowAsync<Arxtic.Application.Common.ConflictException>();
        mine.Status.Should().Be(Arxtic.Domain.LiveSections.SuggestionStatus.Accepted, "reloaded: the first writer won");
        (await database.TextAsync($"SELECT status FROM suggestions WHERE id = '{id}'")).Should().Be("Accepted");
    }

    [PostgresFact]
    public async Task ASettingsSaveThatARunRacesBeforeTheLock_AppliesToTheSectionAsStoredNow()
    {
        await using var database = TemporaryDatabase.Create();
        var race = new SectionRace();
        await using var api = await Api.StartAsync(database, services: race.Install);
        var section = await api.NewSectionAsync(await api.SourceAsync("Pricing", "Starter $12"));
        // A run finishes after the request read the section for its access check, before it took the workspace's lock.
        race.Arm(nameof(ILiveSectionRepository.GetByIdAsync), section, () => RunFinishesAsync(api, section, "hash-of-the-run"));

        var response = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{section}", new { title = "Prices", instruction = "Keep the prices." });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        race.Raced.Should().Be(1);
        (await database.TextAsync($"SELECT title || '|' || instruction || '|' || last_inputs_hash || '|' || (last_run_at IS NOT NULL)::text FROM live_sections WHERE id = '{section}'"))
            .Should().Be("Prices|Keep the prices.|hash-of-the-run|true", "the person's change and the run's are both kept");
    }

    [PostgresFact]
    public async Task ASettingsSaveThatARunRacesAtTheSave_ReadsTheSectionAgain_AndSavesExactlyThePersonsInputs()
    {
        await using var database = TemporaryDatabase.Create();
        var race = new SectionRace();
        await using var api = await Api.StartAsync(database, services: race.Install);
        var first = await api.SourceAsync("Pricing", "Starter $12");
        var second = await api.SourceAsync("Plans", "Team $30");
        var section = await api.NewSectionAsync(first);
        // A run finishes after the request read the section inside the lock, before it saved: the save meets a newer
        // version, after it already sent the inputs' rows, so they must roll back and go again.
        race.Arm(nameof(ILiveSectionRepository.GetLatestAsync), section, () => RunFinishesAsync(api, section, "hash-of-the-run"));

        var response = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{section}", new
        {
            title = "Prices",
            inputs = new object[] { new { kind = "Source", sourceId = second }, new { kind = "Source", sourceId = first, enabled = false } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        race.Raced.Should().Be(1);
        (await database.TextAsync($"SELECT title || '|' || last_inputs_hash FROM live_sections WHERE id = '{section}'"))
            .Should().Be("Prices|hash-of-the-run");
        (await database.TextAsync($"SELECT string_agg(source_id::text || ':' || enabled::text, ',' ORDER BY enabled) FROM live_section_inputs WHERE section_id = '{section}'"))
            .Should().Be($"{first}:false,{second}:true", "one row per input, as the person sent them");
    }

    [PostgresFact]
    public async Task ASectionThatKeepsChanging_StillAnswers409_AndKeepsWhatTheOthersWrote()
    {
        await using var database = TemporaryDatabase.Create();
        var race = new SectionRace();
        await using var api = await Api.StartAsync(database, services: race.Install);
        var section = await api.NewSectionAsync(await api.SourceAsync("Pricing", "Starter $12"));
        race.Arm(nameof(ILiveSectionRepository.GetLatestAsync), section, () => RunFinishesAsync(api, section, "hash-of-the-run"),
            times: SectionWrites.Tries);

        var response = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{section}", new { title = "Prices" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        race.Raced.Should().Be(SectionWrites.Tries);
        (await database.TextAsync($"SELECT title || '|' || last_inputs_hash FROM live_sections WHERE id = '{section}'")).Should().Be("S|hash-of-the-run");
    }

    [PostgresFact]
    public async Task ADeleteThatARunRaces_DeletesTheSection_AndOneDeletedMeanwhileIsGoneToo()
    {
        await using var database = TemporaryDatabase.Create();
        var race = new SectionRace();
        await using var api = await Api.StartAsync(database, services: race.Install);
        var source = await api.SourceAsync("Pricing", "Starter $12");
        var raced = await api.NewSectionAsync(source);
        var vanished = await api.NewSectionAsync(source);

        race.Arm(nameof(ILiveSectionRepository.GetByIdAsync), raced, () => RunFinishesAsync(api, raced, "hash-of-the-run"));
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/sections/{raced}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        race.Arm(nameof(ILiveSectionRepository.GetByIdAsync), vanished, () => database.ExecuteAsync($"DELETE FROM live_sections WHERE id = '{vanished}'"));
        (await api.Alice.DeleteAsync($"/api/workspaces/acme/sections/{vanished}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        race.Raced.Should().Be(2);
        (await database.ScalarAsync("SELECT count(*) FROM live_sections")).Should().Be(0);
    }

    [PostgresFact]
    public async Task ACreateThatThePlacementSweepRaces_Answers201_AndQueuesItsFirstFill()
    {
        await using var database = TemporaryDatabase.Create();
        Api? started = null;
        var racer = new SweepBeforeReturning(() => started!, database);
        await using var api = await Api.StartAsync(database, collab: inner => racer.Wrap(inner));
        started = api;
        var source = await api.SourceAsync("Pricing", "Starter $12");

        var response = await api.Alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{api.Document}/sections",
            new { inputs = new[] { new { kind = "Source", sourceId = source } } });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        racer.Swept.Should().BeTrue("the sweep placed the section while the request waited for the collab service");
        (await database.TextAsync("SELECT status || ' ' || (placed_at IS NOT NULL)::text FROM live_sections")).Should().Be("Active true");
        (await database.ScalarAsync("""SELECT count(*) FROM "UpdateJobs" WHERE "Kind" = 'RunSection' AND "Trigger" = 'FirstFill'""")).Should().Be(1);
    }

    [PostgresFact]
    public async Task AClientInsertedNodeThatSyncsAfterTenMinutes_FindsItsSection()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database);
        var source = await api.SourceAsync("Pricing", "Starter $12");
        var section = await api.NewSectionAsync(source);
        await database.ExecuteAsync("""DELETE FROM "UpdateJobs" """); // its first fill gave up waiting
        await database.ExecuteAsync($"UPDATE live_sections SET created_at = now() - interval '11 minutes' WHERE id = '{section}'");

        await api.SweepPlacementAsync();
        (await database.TextAsync($"SELECT status FROM live_sections WHERE id = '{section}'")).Should().Be("Detached");

        // The editor was offline; its node syncs now.
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow, section));
        await api.SweepPlacementAsync();

        var view = await api.Alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{section}");
        view.GetProperty("status").GetString().Should().Be("Active");
        (await database.TextAsync($"SELECT (placed_at IS NOT NULL)::text FROM live_sections WHERE id = '{section}'")).Should().Be("true");
        (await database.ScalarAsync($"""SELECT count(*) FROM "UpdateJobs" WHERE "TargetId" = '{section}' AND "Trigger" = 'FirstFill'""")).Should().Be(1);

        // A row whose node never arrives goes 30 days after it was detached.
        var never = await api.NewSectionAsync();
        await database.ExecuteAsync($"UPDATE live_sections SET created_at = now() - interval '11 minutes' WHERE id = '{never}'");
        await api.SweepPlacementAsync();
        await database.ExecuteAsync($"UPDATE live_sections SET detached_at = now() - interval '31 days' WHERE id = '{never}'");
        await api.SweepPlacementAsync();
        (await database.ScalarAsync($"SELECT count(*) FROM live_sections WHERE id = '{never}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM live_sections WHERE id = '{section}'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task ASectionThatCameBackPaused_CantBeResumedPastTheLimit()
    {
        await using var database = TemporaryDatabase.Create();
        await using var api = await Api.StartAsync(database, entitlements: TestWorkspaces.Limited("live_sections", 1));
        var a = await api.NewSectionAsync();
        await database.ExecuteAsync($"UPDATE live_sections SET placed_at = now() - interval '1 hour' WHERE id = '{a}'");
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow)); // A's node was deleted
        await api.SweepPlacementAsync();
        var b = await api.NewSectionAsync();
        await database.ExecuteAsync(ProjectionSql(api.Document, DateTime.UtcNow, a, b)); // undo brings A back
        await api.SweepPlacementAsync();
        (await database.TextAsync($"SELECT status FROM live_sections WHERE id = '{a}'")).Should().Be("Paused");

        var resume = await api.Alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{a}", new { status = "Active" });

        resume.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await resume.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("limit-reached");
        (await database.TextAsync("SELECT string_agg(status, ',' ORDER BY created_at) FROM live_sections")).Should().Be("Paused,Active");
    }

    [PostgresFact]
    public async Task FourJobLoops_RunEachJobOnce_AndRecoverAStuckJobOnce_WithoutFailingACycle()
    {
        await using var database = TemporaryDatabase.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString }).Build();
        var errors = new ConcurrentBag<string>();
        var handler = new CountingHandler();
        await using var services = new ServiceCollection()
            .AddLogging(b => b.AddProvider(new ErrorCollector(errors)).SetMinimumLevel(LogLevel.Warning))
            .AddArxticDatabase(configuration)
            .AddScoped<IUpdateJobRepository, UpdateJobRepository>()
            .AddSingleton<IJobHandler>(handler)
            .BuildServiceProvider();
        await database.MigrateAsync();
        await using (var scope = services.CreateAsyncScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<IUpdateJobRepository>();
            for (var i = 0; i < 40; i++)
                await jobs.EnqueueAsync(new UpdateJob(i % 2 == 0 ? JobKind.CheckSource : JobKind.RunSection, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow.AddSeconds(-1)));
        }
        await database.ExecuteAsync("""
            INSERT INTO "UpdateJobs" ("Id","TargetId","Trigger","ScheduledFor","Status","AttemptCount","MaxAttempts","CreatedAtUtc","StartedAtUtc","Kind","Postponements","LockedBy")
            VALUES ('00000000-0000-0000-0000-00000000dead', gen_random_uuid(), 'Schedule', now(), 'Running', 1, 3, now() - interval '2 hours', now() - interval '1 hour', 'CheckSource', 0, 'gone')
            """);
        var processor = new JobProcessorService(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkerOptions { PollIntervalMs = 50, MaxConcurrentJobs = 4 }), services.GetRequiredService<ILogger<JobProcessorService>>());

        await processor.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await database.ScalarAsync("""SELECT count(*) FROM "UpdateJobs" WHERE "Status" = 'Done'""") < 40 && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        await processor.StopAsync(default);

        (await database.ScalarAsync("""SELECT count(*) FROM "UpdateJobs" WHERE "Status" = 'Done'""")).Should().Be(40);
        handler.Runs.Should().HaveCount(40).And.OnlyHaveUniqueItems("each job runs once");
        // Recovered once (waiting for its retry, with the attempt its claim already counted), however many loops
        // found it stuck.
        (await database.TextAsync("""SELECT "Status" || ' ' || "AttemptCount" FROM "UpdateJobs" WHERE "Id" = '00000000-0000-0000-0000-00000000dead'"""))
            .Should().Be("Queued 1");
        errors.Should().BeEmpty("a lost race to recover or claim a job is not an error");
    }

    // ---- helpers ----

    private static string ProjectionSql(Guid document, DateTime updatedAt, params Guid[] sections) => $"""
        INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
        VALUES ('{document}', 'hash', '{"{"}"v":1{"}"}', '', '', to_tsvector('simple', ''),
                ARRAY[{string.Join(",", sections.Select(s => $"'{s}'::uuid"))}]::uuid[], 0, '{updatedAt:O}')
        ON CONFLICT (document_id) DO UPDATE SET section_ids = EXCLUDED.section_ids, updated_at = EXCLUDED.updated_at
        """;

    /// <summary>The API on the database, as Alice (Owner of "Acme") with a project and a document.</summary>
    private sealed class Api : IAsyncDisposable
    {
        public required ArxticApiFactory Factory { get; init; }
        public required HttpClient Alice { get; init; }
        public required Guid Project { get; init; }
        public required Guid Document { get; init; }

        public static async Task<Api> StartAsync(
            TemporaryDatabase database, Dictionary<string, string?>? more = null, Func<ICollabClient, ICollabClient>? collab = null,
            Action<IServiceCollection>? services = null, string entitlements = TestWorkspaces.Everything)
        {
            var inner = new LiveCollabClient();
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup",
                ["App:Role"] = "api"
            };
            foreach (var (key, value) in more ?? [])
                settings[key] = value;
            var factory = new ArxticApiFactory(
                settings,
                configured =>
                {
                    configured.AddSingleton(collab is null ? inner : collab(inner));
                    services?.Invoke(configured);
                },
                inMemoryUsers: false);
            var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry(plan: entitlements));
            var project = (await (await alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" })).Content
                .ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var created = await alice.PostAsJsonAsync("/api/workspaces/acme/documents",
                new { projectId = project, title = "Brief", content = new { markdown = "# Pricing\nStarter $12" } });
            var document = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            return new Api { Factory = factory, Alice = alice, Project = project, Document = document };
        }

        /// <summary>A section the editor inserts itself (so it starts unplaced), reading <paramref name="source"/>.</summary>
        public async Task<Guid> NewSectionAsync(Guid? source = null)
        {
            object body = source is { } id
                ? new { title = "S", placement = new { clientInserted = true }, inputs = new[] { new { kind = "Source", sourceId = id } } }
                : new { title = "S", placement = new { clientInserted = true } };
            var response = await Alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{Document}/sections", body);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public async Task<Guid> SourceAsync(string name, string content) =>
            (await (await Alice.PostAsJsonAsync($"/api/workspaces/acme/projects/{Project}/sources",
                    new { connectorType = "Manual", name, connectionConfig = JsonSerializer.Serialize(new { content }) }))
                .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        public async Task SweepPlacementAsync()
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<IScheduledSweep>().OfType<SectionPlacementSweep>().Single().SweepAsync(default);
        }

        /// <summary>The worker's sweeps once, then every job that is due.</summary>
        public async Task WorkAsync()
        {
            await using (var scope = Factory.Services.CreateAsyncScope())
            {
                foreach (var sweep in scope.ServiceProvider.GetServices<IScheduledSweep>())
                    await sweep.SweepAsync(default);
            }
            var processor = new JobProcessorService(Factory.Services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new WorkerOptions()), Factory.Services.GetRequiredService<ILogger<JobProcessorService>>());
            for (var i = 0; i < 20 && await processor.ProcessCycleAsync(default); i++)
            {
            }
        }

        public async Task RunCheckAsync(UpdateJob job)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetServices<IJobHandler>().Single(h => h.CanRun(job)).RunAsync(job, default);
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    /// <summary>A run of the section finishing as the worker saves it: from its own connection, without the workspace's lock.</summary>
    private static async Task RunFinishesAsync(Api api, Guid sectionId, string inputsHash)
    {
        await using var scope = api.Factory.Services.CreateAsyncScope();
        var worker = new LiveSectionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
        var section = (await worker.GetByIdAsync(sectionId))!;
        section.StartRun(DateTime.UtcNow);
        section.CompleteRun(inputsHash, changed: false, DateTime.UtcNow);
        await worker.SaveChangesAsync();
    }

    /// <summary>
    /// Another writer saving a section at a chosen moment of a request: right after the request's section repository
    /// returns a chosen read of it (<see cref="Arm"/>), as many times as asked.
    /// </summary>
    private sealed class SectionRace
    {
        private readonly object _gate = new();
        private string? _after;
        private Guid _section;
        private Func<Task> _write = () => Task.CompletedTask;
        private int _left;

        public int Raced { get; private set; }

        public void Arm(string after, Guid section, Func<Task> write, int times = 1)
        {
            lock (_gate)
                (_after, _section, _write, _left) = (after, section, write, times);
        }

        /// <summary>Wraps the API's section repository.</summary>
        public void Install(IServiceCollection services)
        {
            services.AddScoped<LiveSectionRepository>();
            services.Replace(ServiceDescriptor.Scoped<ILiveSectionRepository>(provider =>
            {
                var proxy = DispatchProxy.Create<ILiveSectionRepository, Interceptor>();
                ((Interceptor)(object)proxy).Setup(provider.GetRequiredService<LiveSectionRepository>(), this);
                return proxy;
            }));
        }

        private bool Take(MethodInfo method, object?[]? args)
        {
            lock (_gate)
            {
                if (_left == 0 || method.Name != _after || args is not [Guid id, ..] || id != _section)
                    return false;
                _left--;
                return true;
            }
        }

        public class Interceptor : DispatchProxy
        {
            private ILiveSectionRepository _inner = null!;
            private SectionRace _race = null!;

            internal void Setup(ILiveSectionRepository inner, SectionRace race)
            {
                _inner = inner;
                _race = race;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                var result = method!.Invoke(_inner, args);
                return _race.Take(method, args) ? ThenWriteAsync((Task<Arxtic.Domain.LiveSections.LiveSection?>)result!) : result;
            }

            private async Task<Arxtic.Domain.LiveSections.LiveSection?> ThenWriteAsync(Task<Arxtic.Domain.LiveSections.LiveSection?> read)
            {
                var section = await read;
                await _race._write();
                _race.Raced++;
                return section;
            }
        }
    }

    /// <summary>A collab client that, after placing a section and before answering, lets the placement sweep place it too.</summary>
    private sealed class SweepBeforeReturning(Func<Api> api, TemporaryDatabase database)
    {
        public bool Swept { get; private set; }

        public ICollabClient Wrap(ICollabClient inner)
        {
            var proxy = DispatchProxy.Create<ICollabClient, Interceptor>();
            ((Interceptor)(object)proxy).Setup(inner, this);
            return proxy;
        }

        private async Task SweepAsync(Guid documentId, Guid sectionId)
        {
            await database.ExecuteAsync(ProjectionSql(documentId, DateTime.UtcNow, sectionId));
            await api().SweepPlacementAsync();
            Swept = true;
        }

        public class Interceptor : DispatchProxy
        {
            private ICollabClient _inner = null!;
            private SweepBeforeReturning _owner = null!;

            internal void Setup(ICollabClient inner, SweepBeforeReturning owner)
            {
                _inner = inner;
                _owner = owner;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                var result = method!.Invoke(_inner, args);
                return method.Name == nameof(ICollabClient.AddLiveSectionAsync)
                    ? ThenSweepAsync((Task<Projection>)result!, (Guid)args![0]!, ((CollabLiveSectionRequest)args[1]!).SectionId)
                    : result;
            }

            private async Task<Projection> ThenSweepAsync(Task<Projection> placing, Guid documentId, Guid sectionId)
            {
                var projection = await placing;
                await _owner.SweepAsync(documentId, sectionId);
                return projection;
            }
        }
    }

    private sealed class CountingHandler : IJobHandler
    {
        public ConcurrentBag<Guid> Runs { get; } = [];

        public bool CanRun(UpdateJob job) => true;

        public async Task RunAsync(UpdateJob job, CancellationToken cancellationToken)
        {
            Runs.Add(job.Id);
            await Task.Delay(20, cancellationToken);
        }

        public Task<Guid?> GetWorkspaceIdAsync(UpdateJob job, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
    }

    private sealed class ErrorCollector(ConcurrentBag<string> errors) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(errors);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentBag<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                    errors.Add($"{formatter(state, exception)} {exception?.GetType().Name}: {exception?.Message}");
            }
        }
    }
}
