using Arxtic.Application.Connectors;
using Arxtic.Application.GitHub;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Documents;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Infrastructure.Pipeline;
using Arxtic.Infrastructure.Projects;
using Arxtic.Infrastructure.Sources;
using Arxtic.Infrastructure.Sources.Hooks;
using Arxtic.Infrastructure.Workspaces;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// Hooks on a real, freshly migrated database (CONTRACTS C32, C34.1): the hook store, a delivery recorded once, the
/// received and accepted times written at most once a minute, <c>HookPendingAt</c> written beside a check that holds the
/// source, and the shared "read by an active section" rule. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresHookTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task TheStore_KeepsOneHookPerSource_FindsItByItsId_AndLosesItWithTheSource()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (_, project, _) = await WorkspaceAsync(services);
        var source = Source(project);
        await AddAsync<SourcesDbContext>(services, db => db.Sources.Add(source));
        var hookId = HookSecrets.NewHookId();

        await using (var scope = services.CreateAsyncScope())
        {
            var store = Store(scope);
            await store.AddAsync(new SourceHook(source.Id, hookId, HookMode.Token, "v1.envelope", true, Guid.NewGuid(), Now), default);
            await store.SaveChangesAsync(default);
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var store = Store(scope);
            var found = await store.GetByHookIdAsync(hookId, default);
            found!.SourceId.Should().Be(source.Id);
            (await store.ListBySourcesAsync([source.Id, Guid.NewGuid()], default)).Keys.Should().Equal(source.Id);

            var tracked = (await store.GetBySourceAsync(source.Id, default))!;
            var rotated = HookSecrets.NewHookId();
            tracked.Rotate(rotated, "v1.other", Now.AddMinutes(1));
            tracked.Configure(HookMode.GitHub, enabled: false, secretCiphertext: null);
            await store.SaveChangesAsync(default);
            (await store.GetByHookIdAsync(hookId, default)).Should().BeNull("the old hook ID stops at once");
            (await store.GetByHookIdAsync(rotated, default))!.Should().Match<SourceHook>(h =>
                h.Mode == HookMode.GitHub && !h.Enabled && h.SecretCiphertext == "v1.other" && h.RotatedAt == Now.AddMinutes(1));
        }

        await AddAsync<SourcesDbContext>(services, db => db.Sources.Remove(db.Sources.Single(s => s.Id == source.Id)));
        (await database.TextAsync("SELECT count(*) FROM source_hooks")).Should().Be("0", "deleting the source deletes its hook");
    }

    [PostgresFact]
    public async Task ADelivery_IsRecordedOnce_AndPrunedAfterADay()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);

        await using var scope = services.CreateAsyncScope();
        var store = Store(scope);
        (await store.TryRecordDeliveryAsync("github", "hook/d-1", Now, default)).Should().BeTrue();
        (await store.TryRecordDeliveryAsync("github", "hook/d-1", Now.AddSeconds(5), default)).Should().BeFalse("a replay");
        (await store.TryRecordDeliveryAsync("jira", "hook/d-1", Now, default)).Should().BeTrue("another provider's key");
        (await store.TryRecordDeliveryAsync("github", "hook/d-2", Now.AddHours(30), default)).Should().BeTrue();

        (await store.PruneDeliveriesAsync(Now.AddHours(6), default)).Should().Be(2);
        (await store.TryRecordDeliveryAsync("github", "hook/d-1", Now.AddHours(30), default)).Should().BeTrue("pruned keys are new again");

        (await store.TryRecordDeliveryAsync("linear", "hook/d-3", Now.AddHours(30), default)).Should().BeTrue();
        await store.ForgetDeliveryAsync("linear", "hook/d-3", default);
        await store.ForgetDeliveryAsync("linear", "hook/never-recorded", default);
        (await store.TryRecordDeliveryAsync("linear", "hook/d-3", Now.AddHours(30), default)).Should().BeTrue("a forgotten key is new again");
        (await store.TryRecordDeliveryAsync("github", "hook/d-2", Now.AddHours(30), default)).Should().BeFalse("only that key was forgotten");
    }

    [PostgresFact]
    public async Task ReceivedAndAcceptedTimes_AreWrittenAtMostOnceAMinute()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (_, project, _) = await WorkspaceAsync(services);
        var source = Source(project);
        await AddAsync<SourcesDbContext>(services, db =>
        {
            db.Sources.Add(source);
            db.SourceHooks.Add(new SourceHook(source.Id, HookSecrets.NewHookId(), HookMode.Token, "v1.x", true, null, Now));
        });
        string? Times() => database.TextAsync(
            $"SELECT coalesce(last_received_at::text, '-') || ' ' || coalesce(last_accepted_at::text, '-') FROM source_hooks WHERE source_id = '{source.Id}'").Result;

        await using var scope = services.CreateAsyncScope();
        var store = Store(scope);
        await store.TouchAsync(source.Id, Now, accepted: false, default);
        Times().Should().Be("2026-11-25 12:00:00+00 -");
        await store.TouchAsync(source.Id, Now.AddSeconds(30), accepted: true, default);
        Times().Should().Be("2026-11-25 12:00:00+00 2026-11-25 12:00:30+00", "accepted for the first time");
        await store.TouchAsync(source.Id, Now.AddSeconds(50), accepted: true, default);
        Times().Should().Be("2026-11-25 12:00:00+00 2026-11-25 12:00:30+00", "within a minute of both");
        await store.TouchAsync(source.Id, Now.AddSeconds(61), accepted: false, default);
        Times().Should().Be("2026-11-25 12:01:01+00 2026-11-25 12:00:30+00");
    }

    [PostgresFact]
    public async Task AHookDuringACheck_IsWrittenBesideIt_AndTheCheckLeavesTheSourceDue()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (_, project, _) = await WorkspaceAsync(services);
        var source = Source(project, CheckInterval.Daily);
        await AddAsync<SourcesDbContext>(services, db => db.Sources.Add(source));

        await using (var check = services.CreateAsyncScope())
        {
            // The check holds the source from before its fetch; the hook arrives through another context meanwhile.
            var sources = SourceRepository(check);
            var held = (await sources.GetByIdAsync(source.Id))!;
            await using (var hook = services.CreateAsyncScope())
            {
                await SourceRepository(hook).MarkHookPendingAsync(source.Id, Now.AddSeconds(5));
                (await SourceRepository(hook).GetByIdAsync(source.Id))!.UpdateConnectionConfig("{}");
                await SourceRepository(hook).SaveChangesAsync();
            }
            held.HookPendingAt.Should().BeNull("the held entity hasn't seen it");

            (await sources.ReloadAsync(held)).Should().BeTrue();
            held.ConnectionConfig.Should().Be("{}", "an edit is seen too");
            held.RecordCheck(Now, error: null, changed: true, TimeSpan.FromDays(1));
            await sources.SaveChangesAsync();
        }

        (await database.TextAsync($"""SELECT "NextCheckAt"::text || ' ' || coalesce("HookPendingAt"::text, 'null') FROM "Sources" WHERE "Id" = '{source.Id}'"""))
            .Should().Be("2026-11-25 12:00:00+00 2026-11-25 12:00:05+00", "due at once, and the request kept for the next check to see");
    }

    [PostgresFact]
    public async Task AHookAfterTheCheckReadTheSource_SurvivesTheCheck_AndTheSweepQueuesIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (workspace, project, archived) = await WorkspaceAsync(services);
        var source = Source(project, CheckInterval.Daily);
        var unread = Source(project, CheckInterval.Daily);
        await AddAsync<SourcesDbContext>(services, db => db.Sources.AddRange(source, unread));
        var document = await DocumentAsync(services, project);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(Section(document, workspace, source)));

        await using (var check = services.CreateAsyncScope())
        {
            var sources = SourceRepository(check);
            var held = (await sources.GetByIdAsync(source.Id))!;
            await sources.ReloadAsync(held);
            held.RecordCheck(Now, error: null, changed: false, TimeSpan.FromDays(1));
            // The hook comes after the check re-read the source, before it saved.
            await using (var hook = services.CreateAsyncScope())
                await SourceRepository(hook).MarkHookPendingAsync(source.Id, Now.AddSeconds(2));
            await sources.SaveChangesAsync();
        }

        (await database.TextAsync($"""SELECT "HookPendingAt"::text FROM "Sources" WHERE "Id" = '{source.Id}'"""))
            .Should().Be("2026-11-25 12:00:02+00", "the check's save doesn't overwrite it");
        await using (var scope = services.CreateAsyncScope())
        {
            var sections = Sections(scope);
            (await sections.ListSourcesDueForCheckAsync(Now.AddMinutes(1), Now.AddMinutes(-15), 10)).Should().Equal(source.Id);
            (await sections.IsSourceReadAsync(source.Id)).Should().BeTrue();
            (await sections.IsSourceReadAsync(unread.Id)).Should().BeFalse();
            (await sections.IsSourceReadAsync(Guid.NewGuid())).Should().BeFalse("an unknown source");
        }
        _ = archived;
    }

    [PostgresFact]
    public async Task IsSourceRead_FollowsTheSweepsRule()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (workspace, project, archived) = await WorkspaceAsync(services);
        var (live, paused, trashed, old) = (Source(project), Source(project), Source(project), Source(archived));
        await AddAsync<SourcesDbContext>(services, db => db.Sources.AddRange(live, paused, trashed, old));
        var document = await DocumentAsync(services, project);
        var inTrash = await DocumentAsync(services, project, trash: true);
        var inArchive = await DocumentAsync(services, archived);
        var pausedReader = Section(document, workspace, paused);
        pausedReader.Pause(Now);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.AddRange(
            Section(document, workspace, live), pausedReader, Section(inTrash, workspace, trashed), Section(inArchive, workspace, old)));

        await using var scope = services.CreateAsyncScope();
        var sections = Sections(scope);
        var due = await sections.ListSourcesDueForCheckAsync(DateTime.UtcNow.AddMinutes(1), Now.AddMinutes(-15), 10);
        foreach (var source in new[] { live, paused, trashed, old })
            (await sections.IsSourceReadAsync(source.Id)).Should().Be(due.Contains(source.Id), source == live ? "read" : "not read");
        due.Should().Equal(live.Id);
    }

    [PostgresFact]
    public async Task CheckRequests_OnTheDatabase_QueueMergeAndRememberARunningCheck()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (workspace, project, _) = await WorkspaceAsync(services);
        var source = Source(project);
        await AddAsync<SourcesDbContext>(services, db => db.Sources.Add(source));
        var document = await DocumentAsync(services, project);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(Section(document, workspace, source)));

        async Task<CheckRequestResult> HookAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await Requests(scope).RequestAsync(source.Id, TriggerType.Webhook, null, default);
        }

        var first = await HookAsync();
        first.Outcome.Should().Be(CheckRequestOutcome.Queued);
        (await HookAsync()).Should().Be(new CheckRequestResult(CheckRequestOutcome.Merged, first.JobId));

        await using (var scope = services.CreateAsyncScope())
            (await Jobs(scope).ClaimNextJobAsync("worker", JobLane.Pipeline))!.Id.Should().Be(first.JobId!.Value);
        (await HookAsync()).Should().Be(new CheckRequestResult(CheckRequestOutcome.AfterRunning, first.JobId));
        (await database.TextAsync($"""SELECT ("HookPendingAt" IS NOT NULL)::text FROM "Sources" WHERE "Id" = '{source.Id}'"""))
            .Should().Be("true");
        (await database.TextAsync("""SELECT string_agg("Kind" || ':' || "Trigger", ',') FROM "UpdateJobs" """))
            .Should().Be("CheckSource:Webhook", "one check, and never a section run");
    }

    [PostgresFact]
    public async Task TheAppsHook_FindsTheInstallationsSources_AndStopsItsConnection_OnTheDatabase()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (_, project, archived) = await WorkspaceAsync(services);
        var readme = new Source(project.Id, ConnectorType.GitHub, "Repo", """{"owner":"octo-org","repo":"hello-world"}""");
        var other = new Source(archived.Id, ConnectorType.GitHub, "Repo", """{"owner":"octo-org","repo":"hello-world"}""");
        await AddAsync<SourcesDbContext>(services, db => db.Sources.AddRange(readme, other));
        var accounts = services.GetRequiredService<IOutsideAccounts>();
        await accounts.ConnectAsync(new NewOutsideAccount(project.Id, "github", new OutsideProfile("42", "GitHub (octo-org)"), Guid.NewGuid()), default);
        await accounts.ConnectAsync(new NewOutsideAccount(archived.Id, "github", new OutsideProfile("43", "GitHub (other)"), Guid.NewGuid()), default);
        var checks = new FakeSourceCheckRequests();
        async Task<HookAnswer> Deliver(string eventName, string body, string delivery)
        {
            await using var scope = services.CreateAsyncScope();
            var receiver = new GitHubAppHookReceiver(Options.Create(GitHubAppTests.App()), Store(scope), new HookRateLimits(TimeProvider.System),
                new ProjectAccountRepository(scope.ServiceProvider.GetRequiredService<SourcesDbContext>()), SourceRepository(scope),
                new HookWorkspaceGate(
                    new ProjectRepository(scope.ServiceProvider.GetRequiredService<ProjectsDbContext>()),
                    new WorkspaceRepository(scope.ServiceProvider.GetRequiredService<WorkspacesDbContext>()), TimeProvider.System),
                checks, new FakeGitHubAppTokens { State = _ => GitHubInstallationState.Gone }, TimeProvider.System,
                NullLogger<GitHubAppHookReceiver>.Instance);
            var signature = "sha256=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(GitHubAppTests.App().App.WebhookSecret), System.Text.Encoding.UTF8.GetBytes(body)));
            return await receiver.ReceiveAsync(new HookRequest(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-GitHub-Event"] = eventName, ["X-GitHub-Delivery"] = delivery, ["X-Hub-Signature-256"] = signature
                },
                System.Text.Encoding.UTF8.GetBytes(body), null, DateTimeOffset.UtcNow), default);
        }
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "github");

        (await Deliver("push", File.ReadAllText(Path.Combine(fixtures, "push-event.json")), "d-1")).Should().Be(HookAnswer.Accepted);
        (await Deliver("push", File.ReadAllText(Path.Combine(fixtures, "push-event.json")), "d-1")).Should().Be(HookAnswer.Accepted);
        checks.Requests.Select(r => r.SourceId).Should().Equal([readme.Id], "once: the replay is recorded in hook_deliveries");

        (await Deliver("installation", File.ReadAllText(Path.Combine(fixtures, "installation-event.json")), "d-2")).Should().Be(HookAnswer.Accepted);
        (await database.TextAsync("""SELECT string_agg("ExternalId", ',') FROM "OutsideAccounts" WHERE "RefusedAt" IS NOT NULL"""))
            .Should().Be("42", "only the installation that's gone");
    }

    private static async Task<ServiceProvider> MigratedAsync(TemporaryDatabase database)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString })
            .Build();
        var services = new ServiceCollection().AddLogging().AddArxticDatabase(configuration)
            .AddSingleton(TestCredentials.App()).AddOutsideAccounts<SourcesDbContext>().BuildServiceProvider();
        await database.MigrateAsync();
        return services;
    }

    private static async Task AddAsync<TContext>(ServiceProvider services, Action<TContext> add) where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        add(db);
        await db.SaveChangesAsync();
    }

    private static async Task<(Guid Workspace, Project Live, Project Archived)> WorkspaceAsync(ServiceProvider services)
    {
        var team = TestWorkspaces.Team();
        await AddAsync<WorkspacesDbContext>(services, db => db.Workspaces.Add(team));
        var live = new Project("Roadmap", team.Id, Guid.NewGuid());
        var archived = new Project("Old", team.Id, Guid.NewGuid());
        archived.Archive();
        await AddAsync<ProjectsDbContext>(services, db => db.Projects.AddRange(live, archived));
        return (team.Id, live, archived);
    }

    private static async Task<Document> DocumentAsync(ServiceProvider services, Project project, bool trash = false)
    {
        var document = new Document(project.WorkspaceId, project.Id, "Brief", Guid.NewGuid());
        if (trash)
            document.MoveToTrash(DateTime.UtcNow);
        await AddAsync<DocumentsDbContext>(services, db => db.Documents.Add(document));
        return document;
    }

    private static Source Source(Project project, CheckInterval interval = CheckInterval.Daily) =>
        new(project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""", interval);

    private static LiveSection Section(Document document, Guid workspace, params Source[] reads)
    {
        var section = new LiveSection(document.Id, workspace, "Section", "Keep it current", LiveSectionMode.KeepCurrent,
            ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, Guid.NewGuid(), Now, Now);
        section.SetInputs(reads.Select(s => new SectionInputSpec(SectionInputKind.Source, s.Id)).ToList(), Now);
        return section;
    }

    private static SourceHookStore Store(AsyncServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<SourcesDbContext>());

    private static SourceRepository SourceRepository(AsyncServiceScope scope) =>
        new(scope.ServiceProvider.GetRequiredService<SourcesDbContext>());

    private static LiveSectionRepository Sections(AsyncServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());

    private static UpdateJobRepository Jobs(AsyncServiceScope scope) =>
        new(scope.ServiceProvider.GetRequiredService<PipelineDbContext>(), NullLogger<UpdateJobRepository>.Instance);

    private static SourceCheckRequests Requests(AsyncServiceScope scope) =>
        new(SourceRepository(scope), Sections(scope), Jobs(scope), Options.Create(new SourceHooksOptions()),
            Options.Create(new Arxtic.Application.Worker.WorkerOptions()), TimeProvider.System, NullLogger<SourceCheckRequests>.Instance);
}
