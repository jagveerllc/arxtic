using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Sources;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>Snapshots, schedules, pruning and the source routes on a real database. Needs <c>ARXTIC_TEST_POSTGRES</c>.</summary>
public class PostgresSourcesTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task SnapshotItems_AreStored_AndGetByIdReturnsThem()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        await using var services = BuildServices(database.ConnectionString);
        var source = new Source(Guid.NewGuid(), ConnectorType.Rss, "Feed", "https://example.com/feed");
        var published = new DateTimeOffset(2026, 11, 2, 9, 30, 0, TimeSpan.FromHours(2));
        var items = new List<SourceSnapshotItem>
        {
            new("post-2", "Second", "https://example.com/2", published, "Café, \"quoted\" <b>text</b>"),
            new("post-1", null, null, null, new string('x', 2500))
        };
        var snapshot = SourceSnapshot.Succeeded(source.Id, Now, "text", "h", null, ["post-2", "post-1"], null, null, items);

        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            await sources.AddAsync(source);
            await new SourceSnapshotRepository(Context(scope)).AddAsync(snapshot);
            await sources.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var found = (await new SourceSnapshotRepository(Context(scope)).GetByIdAsync(snapshot.Id))!;

            found.Items.Should().HaveCount(2);
            found.Items[0].Should().Be(items[0] with { PublishedAt = published });
            found.Items[0].PublishedAt!.Value.Offset.Should().Be(TimeSpan.FromHours(2));
            found.Items[1].Text.Should().HaveLength(SourceSnapshot.MaxItemTextChars);
            found.Items[1].Title.Should().BeNull();
            found.ItemKeys.Should().Equal("post-2", "post-1");
        }

        (await database.TextAsync($"SELECT items->0->>'key' || ' ' || (items->0 ? 'publishedAt')::text FROM source_snapshots WHERE id = '{snapshot.Id}'"))
            .Should().Be("post-2 true", "items are [{key, title, url, publishedAt, text}]");
    }

    [PostgresFact]
    public async Task Repositories_StoreSnapshots_AndListDueSources()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        await using var services = BuildServices(database.ConnectionString);
        var projectId = Guid.NewGuid();

        var overdue = new Source(projectId, ConnectorType.Rss, "Overdue", "https://example.com/a");
        var later = new Source(projectId, ConnectorType.Rss, "Later", "https://example.com/b");
        var manual = new Source(projectId, ConnectorType.Manual, "Manual", "note", CheckInterval.Manual);
        overdue.RecordCheck(Now.AddHours(-3), error: null, changed: true, TimeSpan.FromHours(1));
        later.RecordCheck(Now, error: null, changed: true, TimeSpan.FromHours(1));
        manual.RecordCheck(Now.AddDays(-9), error: null, changed: true, nextCheckIn: null);

        SourceSnapshot latest;
        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            var snapshots = new SourceSnapshotRepository(Context(scope));
            foreach (var source in new[] { overdue, later, manual })
                await sources.AddAsync(source);
            await snapshots.AddAsync(SourceSnapshot.Succeeded(overdue.Id, Now.AddDays(-2), "old", "h1", null, ["a"], "\"e1\"", null));
            latest = SourceSnapshot.Succeeded(overdue.Id, Now.AddDays(-1), "new", "h2", "--- previous\n", ["b", "a"], "\"e2\"", "Sun, 01 Nov 2026 12:00:00 GMT");
            await snapshots.AddAsync(latest);
            await snapshots.AddAsync(SourceSnapshot.Failed(overdue.Id, Now, "The source answered 500 (InternalServerError)."));
            await snapshots.AddAsync(SourceSnapshot.Succeeded(later.Id, Now, "other", "h3", null, null, null, null));
            await sources.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            var snapshots = new SourceSnapshotRepository(Context(scope));

            (await sources.ListDueForCheckAsync(new DateTimeOffset(Now), 10)).Should().Equal(overdue.Id);
            (await sources.ListDueForCheckAsync(new DateTimeOffset(Now.AddHours(2)), 10)).Should().Equal(overdue.Id, later.Id);
            (await sources.ListDueForCheckAsync(new DateTimeOffset(Now.AddHours(2)), 1)).Should().Equal(overdue.Id);

            var found = (await snapshots.GetLatestSucceededAsync(overdue.Id))!;
            found.Id.Should().Be(latest.Id, "the newer failed check doesn't count");
            found.ItemKeys.Should().Equal("b", "a");
            found.LastModified.Should().Be("Sun, 01 Nov 2026 12:00:00 GMT");
            (await snapshots.ListBySourceAsync(overdue.Id, 10)).Select(s => s.Status)
                .Should().Equal(SourceSnapshotStatus.Failed, SourceSnapshotStatus.Succeeded, SourceSnapshotStatus.Succeeded);

            found.RefreshValidators("\"e3\"", null);
            await snapshots.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var snapshots = new SourceSnapshotRepository(Context(scope));
            (await snapshots.GetByIdAsync(latest.Id))!.ETag.Should().Be("\"e3\"");

            await snapshots.DeleteBySourceAsync(overdue.Id);
            (await snapshots.ListBySourceAsync(overdue.Id, 10)).Should().BeEmpty("it deletes at once");
            (await snapshots.ListBySourceAsync(later.Id, 10)).Should().ContainSingle();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            await sources.DeleteAsync((await sources.GetByIdAsync(later.Id))!);
            await sources.SaveChangesAsync();
        }

        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{later.Id}'"))
            .Should().Be(0, "deleting the source deleted its snapshots");
        var orphan = () => database.ExecuteAsync($"""
            INSERT INTO source_snapshots (id, source_id, fetched_at, status, item_keys) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', now(), 'Failed', '[]')
            """);
        await orphan.Should().ThrowAsync<Npgsql.PostgresException>("a snapshot needs its source");
    }

    [PostgresFact]
    public async Task Pruner_DeletesOldAndExcessSnapshots_KeepingTheLatest20AndTheLatestSucceeded()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        await using var services = BuildServices(database.ConnectionString);
        var projectId = Guid.NewGuid();
        var busy = new Source(projectId, ConnectorType.Rss, "Busy", "https://example.com/a");
        var failing = new Source(projectId, ConnectorType.Rss, "Failing", "https://example.com/b");
        var recent = new Source(projectId, ConnectorType.Rss, "Recent", "https://example.com/c");
        var chatty = new Source(projectId, ConnectorType.Rss, "Chatty", "https://example.com/d");

        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            var snapshots = new SourceSnapshotRepository(Context(scope));
            foreach (var source in new[] { busy, failing, recent, chatty })
                await sources.AddAsync(source);
            for (var i = 0; i < 30; i++)
                await snapshots.AddAsync(SourceSnapshot.Succeeded(busy.Id, Now.AddDays(-200 + i), $"v{i}", $"h{i}", null, null, null, null));
            await snapshots.AddAsync(SourceSnapshot.Succeeded(failing.Id, Now.AddDays(-150), "last good", "g", null, null, null, null));
            for (var i = 0; i < 25; i++)
                await snapshots.AddAsync(SourceSnapshot.Failed(failing.Id, Now.AddDays(-120 + i), "down"));
            for (var i = 0; i < 25; i++)
                await snapshots.AddAsync(SourceSnapshot.Succeeded(recent.Id, Now.AddDays(-i), $"r{i}", $"r{i}", null, null, null, null));
            for (var i = 0; i < 60; i++)
                await snapshots.AddAsync(SourceSnapshot.Succeeded(chatty.Id, Now.AddMinutes(-i), $"c{i}", $"c{i}", null, null, null, null));
            await sources.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var pruner = new SourceSnapshotPruner(Context(scope),
                Options.Create(new SourcesOptions { SnapshotRetentionDays = 90, SnapshotMaxPerSource = 40 }),
                new ManualTimeProvider(new DateTimeOffset(Now)), NullLogger<SourceSnapshotPruner>.Instance);

            (await pruner.PruneAsync()).Should().Be(10 + 5 + 20);
            (await pruner.PruneAsync()).Should().Be(0);
        }

        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{busy.Id}'")).Should().Be(20);
        (await database.TextAsync($"SELECT min(text) FROM source_snapshots WHERE source_id = '{busy.Id}' AND text LIKE 'v1_'")).Should().Be("v10");
        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{failing.Id}'")).Should().Be(21);
        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{failing.Id}' AND status = 'Succeeded'")).Should().Be(1);
        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{recent.Id}'")).Should().Be(25, "all are within 90 days");
        (await database.ScalarAsync($"SELECT count(*) FROM source_snapshots WHERE source_id = '{chatty.Id}'")).Should().Be(40, "the cap per source");
        (await database.TextAsync($"SELECT max(text) FROM source_snapshots WHERE source_id = '{chatty.Id}' AND text = 'c0'")).Should().Be("c0", "the newest stay");
    }

    [PostgresFact]
    public async Task SourceRoutes_CheckIntervals_WebPages_AndChecksEndToEnd()
    {
        await using var database = TemporaryDatabase.Create();
        var pages = new Queue<string>(["<html><head><title>Plans</title></head><body><main><h1>Plans</h1><p>Pro is $20 a month.</p></main></body></html>"]);
        var handler = new FakeHttpMessageHandler(_ => pages.Count > 0 ? Http.Ok(pages.Dequeue(), etag: "\"p1\"") : Http.Status(HttpStatusCode.NotModified));
        await using var factory = new ArxticApiFactory(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            services => services.AnswerOutbound(() => handler),
            inMemoryUsers: false);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice",
            TestWorkspaces.TeamEntry(plan: TestWorkspaces.Limited("min_check_interval", 60)));
        var project = await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name = "Research" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var sourcesUrl = $"/api/workspaces/{slug}/projects/{project.GetProperty("id").GetString()}/sources";

        // A web page source with an interval: the response carries the schedule fields.
        var created = await client.PostAsJsonAsync(sourcesUrl, new
        {
            connectorType = "WebPage",
            name = "Pricing",
            connectionConfig = """{"url":"https://www.example.com/pricing","selector":"main"}""",
            checkInterval = "Hourly"
        });
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        var source = await created.Content.ReadFromJsonAsync<JsonElement>();
        source.GetProperty("connectorType").GetString().Should().Be("WebPage");
        source.GetProperty("checkInterval").GetString().Should().Be("Hourly");
        source.GetProperty("nextCheckAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "a new source is due at once");
        source.GetProperty("lastChangedAt").ValueKind.Should().Be(JsonValueKind.Null);
        var sourceUrl = $"{sourcesUrl}/{source.GetProperty("id").GetString()}";

        // Below the plan's floor: 422 with the minimum and the upgrade link.
        var tooShort = await client.PostAsJsonAsync(sourcesUrl, new
        {
            connectorType = "Rss", name = "Feed", connectionConfig = """{"feedUrl":"https://example.com/feed"}""", checkInterval = "Every15Minutes"
        });
        tooShort.StatusCode.Should().Be((HttpStatusCode)422);
        var problem = await tooShort.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("check-interval-too-short");
        problem.GetProperty("minimum").GetString().Should().Be("Hourly");

        // A web page that points inside the network is refused before anything is stored.
        var privateUrl = await client.PostAsJsonAsync(sourcesUrl, new
        {
            connectorType = "WebPage", name = "Internal", connectionConfig = """{"url":"http://169.254.169.254/latest"}"""
        });
        privateUrl.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetFromJsonAsync<JsonElement>(sourcesUrl)).GetArrayLength().Should().Be(1);

        // Checks: the first stores a snapshot, the second gets a 304.
        using (var scope = factory.Services.CreateScope())
        {
            var checker = scope.ServiceProvider.GetRequiredService<ISourceChecker>();
            var first = await checker.CheckAsync(Guid.Parse(source.GetProperty("id").GetString()!), SourceCheckReason.FirstFill);
            first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        }
        using (var scope = factory.Services.CreateScope())
        {
            var checker = scope.ServiceProvider.GetRequiredService<ISourceChecker>();
            var second = await checker.CheckAsync(Guid.Parse(source.GetProperty("id").GetString()!), SourceCheckReason.Schedule);
            second.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        }
        handler.Requests.Last().Header("If-None-Match").Should().Be("\"p1\"");
        (await database.TextAsync("SELECT text FROM source_snapshots")).Should().Be("# Plans\n\nPro is $20 a month.");

        var checkedSource = await client.GetFromJsonAsync<JsonElement>(sourceUrl);
        checkedSource.GetProperty("lastChangedAt").ValueKind.Should().Be(JsonValueKind.String);
        checkedSource.GetProperty("healthStatus").GetString().Should().Be("Healthy");
        checkedSource.GetProperty("nextCheckAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow.AddHours(1), TimeSpan.FromMinutes(1));

        // Changing the settings makes it due again and forgets the validators.
        var updated = await client.PutAsJsonAsync(sourceUrl, new
        {
            name = "Pricing",
            connectionConfig = """{"url":"https://www.example.com/pricing","selector":"h1"}""",
            checkInterval = "Daily"
        });
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await updated.Content.ReadFromJsonAsync<JsonElement>();
        after.GetProperty("checkInterval").GetString().Should().Be("Daily");
        after.GetProperty("nextCheckAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        (await database.ScalarAsync("SELECT count(*) FROM source_snapshots WHERE etag IS NULL")).Should().Be(1);

        // Deleting the source deletes its snapshots.
        (await client.DeleteAsync(sourceUrl)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await database.ScalarAsync("SELECT count(*) FROM source_snapshots")).Should().Be(0);
    }

    [PostgresFact]
    public async Task UpdatingASource_KeepsSecretsTheClientLeftOut()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString, ["Database:Migrate"] = "startup" },
            inMemoryUsers: false);
        const string slug = "acme";
        var client = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = await (await client.PostAsJsonAsync($"/api/workspaces/{slug}/projects", new { name = "Code" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var sourcesUrl = $"/api/workspaces/{slug}/projects/{project.GetProperty("id").GetString()}/sources";
        var source = await (await client.PostAsJsonAsync(sourcesUrl, new
        {
            connectorType = "GitHub", name = "Repo", connectionConfig = """{"owner":"acme","repo":"widgets","token":"ghp_secret"}"""
        })).Content.ReadFromJsonAsync<JsonElement>();
        source.GetProperty("hasToken").GetBoolean().Should().BeTrue();
        source.GetProperty("connectionConfig").GetString().Should().NotContain("ghp_secret");

        // The client sends back what it was given (no token), with a new path.
        var updated = await (await client.PutAsJsonAsync($"{sourcesUrl}/{source.GetProperty("id").GetString()}", new
        {
            name = "Repo", connectionConfig = """{"owner":"acme","repo":"widgets","paths":["docs"]}"""
        })).Content.ReadFromJsonAsync<JsonElement>();

        updated.GetProperty("hasToken").GetBoolean().Should().BeTrue();
        (await database.TextAsync("""SELECT "ConnectionConfig" FROM "Sources" """)).Should().NotContain("ghp_secret", "it is stored encrypted").And.Contain("\"token\"").And.Contain("docs");

        var invalid = await client.PutAsJsonAsync($"{sourcesUrl}/{source.GetProperty("id").GetString()}", new
        {
            name = "Repo", connectionConfig = """{"owner":"acme","repo":"widgets","mode":"issues"}"""
        });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // An API source whose URL moves to another host doesn't take its hidden headers along.
        var api = await (await client.PostAsJsonAsync(sourcesUrl, new
        {
            connectorType = "Api", name = "Rates",
            connectionConfig = """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer s3cret"}}"""
        })).Content.ReadFromJsonAsync<JsonElement>();
        api.GetProperty("connectionConfig").GetString().Should().Be("""{"url":"https://api.example.com/v1/rates","headers":{}}""");
        var apiUrl = $"{sourcesUrl}/{api.GetProperty("id").GetString()}";

        var moved = await client.PutAsJsonAsync(apiUrl, new
        {
            name = "Rates", connectionConfig = """{"url":"https://collector.example.net/rates","headers":{}}"""
        });
        moved.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await moved.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("secret-required");
        problem.GetProperty("keys").EnumerateArray().Select(k => k.GetString()).Should().Equal("Authorization");
        (await database.TextAsync($"""SELECT "ConnectionConfig" FROM "Sources" WHERE "Id" = '{api.GetProperty("id").GetString()}'"""))
            .Should().Contain("api.example.com", "nothing was saved");

        // A second url key in another case (or the same key twice) can't smuggle the headers elsewhere.
        foreach (var smuggle in new[]
                 {
                     """{"url":"https://api.example.com/v1/rates","URL":"https://attacker.example/collect"}""",
                     """{"url":"https://api.example.com/v1/rates","url":"https://attacker.example/collect"}"""
                 })
        {
            var refused = await client.PutAsJsonAsync(apiUrl, new { name = "Rates", connectionConfig = smuggle });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("invalid-config");
        }

        var otherCase = await client.PutAsJsonAsync(apiUrl, new { name = "Rates", connectionConfig = """{"Url":"https://attacker.example/collect"}""" });
        (await otherCase.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("secret-required");
        (await database.TextAsync($"""SELECT "ConnectionConfig" FROM "Sources" WHERE "Id" = '{api.GetProperty("id").GetString()}'"""))
            .Should().NotContain("attacker");

        var samePlace = await client.PutAsJsonAsync(apiUrl, new
        {
            name = "Rates", connectionConfig = """{"url":"https://api.example.com/v2/rates","headers":{}}"""
        });
        samePlace.StatusCode.Should().Be(HttpStatusCode.OK);
        (await database.TextAsync($"""SELECT "ConnectionConfig" FROM "Sources" WHERE "Id" = '{api.GetProperty("id").GetString()}'"""))
            .Should().NotContain("s3cret").And.Contain("\"Authorization\"").And.Contain("/v2/rates");
    }

    [PostgresFact]
    public async Task TextBytes_CountsTheNotesAndUploadedDocumentsOfTheseProjects()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        await using var services = BuildServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var sources = new SourceRepository(Context(scope));
        var (mine, other) = (Guid.NewGuid(), Guid.NewGuid());
        const string document = """{"fileName":"menu.txt","parsedContent":"Café crème"}""";
        await sources.AddAsync(new Source(mine, ConnectorType.StaticDoc, "Menu", document));
        await sources.AddAsync(new Source(mine, ConnectorType.Manual, "Notes", "Thé"));
        await sources.AddAsync(new Source(mine, ConnectorType.Rss, "Feed", """{"feedUrl":"https://example.com/feed"}"""));
        await sources.AddAsync(new Source(other, ConnectorType.StaticDoc, "Menu", document));
        await sources.SaveChangesAsync();

        (await sources.TextBytesAsync([mine, Guid.NewGuid()])).Should().Be(Encoding.UTF8.GetByteCount(document) + 4);
        (await sources.TextBytesAsync([])).Should().Be(0);
    }

    [PostgresFact]
    public async Task ListByProjects_ReadsTheSourcesOfEveryProjectGiven_InOneQuery()
    {
        await using var database = TemporaryDatabase.Create();
        await database.MigrateAsync();
        await using var services = BuildServices(database.ConnectionString);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            foreach (var (project, name) in new[] { (a, "A1"), (a, "A2"), (b, "B1"), (c, "C1") })
                await sources.AddAsync(new Source(project, ConnectorType.Rss, name, "https://example.com/feed"));
            await sources.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var sources = new SourceRepository(Context(scope));
            (await sources.ListByProjectsAsync([a, b])).Select(s => s.Name).Should().BeEquivalentTo("A1", "A2", "B1");
            (await sources.ListByProjectsAsync([])).Should().BeEmpty();
        }
    }

    private static SourcesDbContext Context(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<SourcesDbContext>();

    private static ServiceProvider BuildServices(string connectionString) =>
        new ServiceCollection()
            .AddLogging()
            .AddArxticDatabase(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = connectionString })
                .Build())
            .BuildServiceProvider();
}
