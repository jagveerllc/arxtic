using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Documents;
using Arxtic.Infrastructure.LiveSections;
using Arxtic.Infrastructure.Pipeline;
using Arxtic.Infrastructure.Projects;
using Arxtic.Infrastructure.Sources;
using Arxtic.Infrastructure.Workspaces;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// Live sections and jobs on a real, freshly migrated database: the sweeps' queries across the sources, projects,
/// documents and projections tables, the cascades, jsonb round trips, one active job per kind and target, and the
/// <c>live_sections</c> limit under concurrent requests. Needs <c>ARXTIC_TEST_POSTGRES</c>.
/// </summary>
public sealed class PostgresLiveSectionsTests
{
    private static readonly DateTime Now = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);

    [PostgresFact]
    public async Task ManualFollowUps_UseTheSameModelPolicyAsTheWorker()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var team = TestWorkspaces.Team();
        await AddAsync<WorkspacesDbContext>(services, db => db.Workspaces.Add(team));
        var (project, _) = await AddProjectsAsync(services, team.Id);
        var doc = await AddDocumentAsync(services, project);
        var matrix = new List<LiveSection>();
        foreach (var (mode, instruction) in new[] { (LiveSectionMode.KeepCurrent, "Update"), (LiveSectionMode.Watch, ""),
                     (LiveSectionMode.AddItems, "Summarize"), (LiveSectionMode.AddItems, "") })
        foreach (var trigger in new[] { TriggerType.Manual, TriggerType.SourceChange })
        {
            var s = Section(doc, team.Id);
            s.Update("Feed", instruction, mode, ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, Now, TimeSpan.Zero);
            s.MarkInputsChanged(trigger, Now, TimeSpan.Zero, Guid.NewGuid());
            matrix.Add(s);
        }
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.AddRange(matrix));
        await using var scope = services.CreateAsyncScope();
        foreach (var (aiOff, capped) in new[] { (false, false), (false, true), (true, false) })
        {
            var due = await Repository(scope).ListDueAsync(new DueQuery(Now.AddMinutes(1), aiOff, capped ? [team.Id] : [], Now), 20);
            var expected = matrix.Where(s => !(aiOff || capped) ||
                !Application.LiveSections.SectionRunPolicy.NeedsModel(s, Application.LiveSections.SectionRunPolicy.DueTrigger(s)));
            due.Select(s => s.Id).Should().BeEquivalentTo(expected.Select(s => s.Id));
        }
    }

    [PostgresFact]
    public async Task TheSweepQueries_SeeOnlyActiveSectionsInLiveDocuments()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var team = TestWorkspaces.Team();
        await AddAsync<WorkspacesDbContext>(services, db => db.Workspaces.Add(team));
        var workspace = team.Id;
        var (project, archived) = await AddProjectsAsync(services, workspace);
        var live = await AddDocumentAsync(services, project);
        var trashed = await AddDocumentAsync(services, project, trash: true);
        var old = await AddDocumentAsync(services, archived);
        var (due, notDue, unused, onlyPaused, inTrash) = (Source(project), Source(project), Source(project), Source(project), Source(project));
        notDue.RecordCheck(Now, error: null, changed: false, TimeSpan.FromHours(1));
        await AddAsync<SourcesDbContext>(services, db => db.Sources.AddRange(due, notDue, unused, onlyPaused, inTrash));

        var reader = Section(live, workspace, due, notDue);
        var paused = Section(live, workspace, onlyPaused);
        paused.Pause(Now);
        var trashedReader = Section(trashed, workspace, inTrash);
        var archivedReader = Section(old, workspace, due);
        foreach (var (section, ago) in new[] { (reader, 10), (paused, 9), (trashedReader, 8), (archivedReader, 7) })
            section.MarkInputsChanged(TriggerType.SourceChange, Now.AddMinutes(-ago), TimeSpan.Zero);
        var watch = Section(live, workspace);
        watch.Update("Compare", "", LiveSectionMode.Watch, ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, Now, TimeSpan.Zero);
        watch.MarkInputsChanged(TriggerType.UpstreamChange, Now.AddMinutes(-5), TimeSpan.Zero);
        var later = Section(live, workspace);
        later.MarkInputsChanged(TriggerType.SourceChange, Now, TimeSpan.FromHours(1));
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.AddRange(reader, paused, trashedReader, archivedReader, watch, later));

        await using (var scope = services.CreateAsyncScope())
        {
            var sections = Repository(scope);
            var failedSince = Now.AddMinutes(-15);
            (await sections.ListSourcesDueForCheckAsync(Now.AddSeconds(1), failedSince, 10)).Should().Equal(due.Id);
            (await sections.ListDueWorkspacesAsync(Now.AddSeconds(1))).Should().Equal(workspace);

            var dueNow = await sections.ListDueAsync(new DueQuery(Now.AddSeconds(1), AiOff: false, [], failedSince), 10);
            dueNow.Select(s => s.Id).Should().Equal(reader.Id, watch.Id);
            dueNow[0].Inputs.Should().HaveCount(2, "inputs come with the section");
            (await sections.ListDueAsync(new DueQuery(Now.AddSeconds(1), AiOff: true, [], failedSince), 10))
                .Select(s => s.Id).Should().Equal([watch.Id], "with AI off only the Watch section can run");
            (await sections.ListDueAsync(new DueQuery(Now.AddSeconds(1), AiOff: false, [workspace], failedSince), 10))
                .Select(s => s.Id).Should().Equal([watch.Id], "nor in a workspace without AI");
        }

        // An active or recently failed job keeps a section and a source out; a deleted workspace too.
        await using (var scope = services.CreateAsyncScope())
        {
            var jobs = Jobs(scope);
            await jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, reader.Id, TriggerType.SourceChange, Now));
            var failed = await jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, due.Id, TriggerType.Schedule, Now));
            failed.Claim("worker");
            failed.MarkFailed("boom");
            await jobs.SaveChangesAsync();
            var sections = Repository(scope);
            (await sections.ListDueAsync(new DueQuery(Now.AddSeconds(1), false, [], Now.AddMinutes(-15)), 10)).Select(s => s.Id).Should().Equal(watch.Id);
            (await sections.ListSourcesDueForCheckAsync(Now.AddSeconds(1), Now.AddMinutes(-15), 10)).Should().BeEmpty();
            (await sections.ListSourcesDueForCheckAsync(Now.AddSeconds(1), Now.AddMinutes(15), 10)).Should().Equal([due.Id], "once the backoff has passed");
        }
        await database.ExecuteAsync($"UPDATE \"Workspaces\" SET \"DeletedAtUtc\" = now() WHERE \"Id\" = '{workspace}'");
        await using (var scope = services.CreateAsyncScope())
        {
            var sections = Repository(scope);
            (await sections.ListDueAsync(new DueQuery(Now.AddSeconds(1), false, [], Now.AddMinutes(15)), 10)).Should().BeEmpty();
            (await sections.ListDueWorkspacesAsync(Now.AddSeconds(1))).Should().BeEmpty();
            (await sections.ListSourcesDueForCheckAsync(Now.AddSeconds(1), Now.AddMinutes(15), 10)).Should().BeEmpty();
        }
    }

    [PostgresFact]
    public async Task Placement_CountsAndDeletes_FollowTheDocuments()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var workspace = Guid.NewGuid();
        var (project, _) = await AddProjectsAsync(services, workspace);
        var document = await AddDocumentAsync(services, project);
        var otherDocument = await AddDocumentAsync(services, project);

        var present = Section(document, workspace, placedAt: Now.AddHours(-1));
        var gone = Section(document, workspace, placedAt: Now.AddHours(-1));
        var back = Section(document, workspace, placedAt: Now.AddHours(-1));
        back.Detach(Now.AddMinutes(-30));
        var arrived = Section(document, workspace, placedAt: null);
        var abandoned = Section(document, workspace, placedAt: null, createdAt: Now.AddHours(-3));
        var reader = Section(otherDocument, workspace);
        reader.SetInputs([new(SectionInputKind.Section, present.Id)], Now);
        var stale = Section(document, workspace);
        stale.MarkStale("Pricing changed", "hash", Now);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.AddRange(present, gone, back, arrived, abandoned, reader, stale));
        await database.ExecuteAsync(ProjectionSql(document, Now, present.Id, back.Id, arrived.Id, stale.Id));

        await using (var scope = services.CreateAsyncScope())
        {
            var changes = await Repository(scope).ListPlacementChangesAsync(Now.AddSeconds(-30), Now.AddHours(-1), 100);
            changes.Should().BeEquivalentTo([
                new SectionPlacement(gone.Id, false),
                new SectionPlacement(back.Id, true),
                new SectionPlacement(arrived.Id, true),
                new SectionPlacement(abandoned.Id, false)
            ]);
        }

        // Suggestions keep jsonb lists and count per document.
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), workspace, document.Id, present.Id, Guid.NewGuid(), "Pricing", "Starter rose.",
            [new SuggestionEditDraft("b1", "replace", "| Starter | $15 |", SuggestionEditVerdict.Flagged, ["UnsupportedNumber"],
                [new SuggestionCitation(Guid.NewGuid(), Guid.NewGuid(), null, "Pricing page", "Starter $15/mo", "https://example.com", DateTimeOffset.UtcNow, true)])],
            Now);
        suggestion.RecordPatch([0], false, [0], new Dictionary<int, string>(), ["b1"], Now);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Suggestions.Add(suggestion));
        await AddAsync<LiveSectionsDbContext>(services, db => db.Items.Add(
            new LiveSectionItem(present.Id, Guid.NewGuid(), "guid-1", "v1", "https://example.com/v1", DateTimeOffset.UtcNow, SectionItemState.Pending, Now)));

        await using (var scope = services.CreateAsyncScope())
        {
            var repository = Repository(scope);
            var counts = await repository.CountByDocumentsAsync([document.Id, otherDocument.Id]);
            counts.Should().ContainKey(document.Id).WhoseValue.Should().Be(new DocumentSectionCounts(1, 1));
            counts.Should().NotContainKey(otherDocument.Id);
            (await repository.ListDocumentsNeedingReviewAsync(workspace)).Should().Equal(document.Id);

            var read = await new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>()).GetByIdAsync(suggestion.Id);
            read!.Blocks.Should().Equal("b1");
            var edit = read.Edits.Single();
            edit.Reasons.Should().Equal("UnsupportedNumber");
            edit.Citations.Single().Quote.Should().Be("Starter $15/mo");
            edit.Citations.Single().Verified.Should().BeTrue();
            (await new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>())
                .ListPendingIdsBySectionsAsync([present.Id])).Should().ContainKey(present.Id);
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var suggestions = new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
            (await suggestions.ListAppliedAsync([document.Id], Now.AddDays(-1), Now.AddDays(1))).Should().BeEmpty("it waits");
            (await suggestions.GetByIdAsync(suggestion.Id))!.ResolveBlocks(accept: true, ["b1"], [], Guid.NewGuid(), Now);
            await suggestions.SaveChangesAsync();
            (await suggestions.ListAppliedAsync([document.Id], Now.AddDays(-1), Now.AddDays(1))).Should().ContainSingle(s => s.Id == suggestion.Id);
            (await suggestions.ListAppliedAsync([otherDocument.Id], Now.AddDays(-1), Now.AddDays(1))).Should().BeEmpty();
            (await suggestions.ListAppliedAsync([document.Id], Now.AddDays(-2), Now.AddDays(-1))).Should().BeEmpty();
        }

        await using (var scope = services.CreateAsyncScope())
            (await Repository(scope).DeleteByDocumentAsync(document.Id)).Should().HaveCount(6);

        foreach (var (table, left) in new[] { ("live_sections", 1L), ("live_section_inputs", 0L), ("live_section_items", 0L), ("suggestions", 0L), ("suggestion_edits", 0L) })
            (await database.ScalarAsync($"SELECT count(*) FROM {table}")).Should().Be(left, $"{table} follows the document");
    }

    [PostgresFact]
    public async Task InputsNameASourceOrASection_AndADeletedSectionsSuggestionsStay()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var workspace = Guid.NewGuid();
        var (project, _) = await AddProjectsAsync(services, workspace);
        var document = await AddDocumentAsync(services, project);
        var section = Section(document, workspace);
        section.Update("Weekly", "", LiveSectionMode.AddItems, ChangesMode.ApplyAutomatically,
            new SectionRhythm(RhythmKind.Weekly, new TimeOnly(9, 30), DayOfWeek.Monday, "Europe/Berlin"), AddPosition.Bottom, Now, TimeSpan.Zero);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(section));
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), workspace, document.Id, section.Id, Guid.NewGuid(), "Weekly", "New items.", [], Now);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Suggestions.Add(suggestion));

        await using (var scope = services.CreateAsyncScope())
        {
            var read = await Repository(scope).GetByIdAsync(section.Id);
            read!.Rhythm.Should().Be(new SectionRhythm(RhythmKind.Weekly, new TimeOnly(9, 30), DayOfWeek.Monday, "Europe/Berlin"));
            read.Mode.Should().Be(LiveSectionMode.AddItems);
            read.AddPosition.Should().Be(AddPosition.Bottom);
        }

        await FluentActions.Invoking(() => database.ExecuteAsync(
                $"INSERT INTO live_section_inputs (id, section_id, kind, enabled, created_at) VALUES (gen_random_uuid(), '{section.Id}', 'Source', true, now())"))
            .Should().ThrowAsync<PostgresException>("an input names exactly one source or section");

        await using (var scope = services.CreateAsyncScope())
        {
            var repository = Repository(scope);
            await repository.DeleteAsync((await repository.GetByIdAsync(section.Id))!);
            await repository.SaveChangesAsync();
        }
        (await database.TextAsync($"SELECT section_id IS NULL FROM suggestions WHERE id = '{suggestion.Id}'")).Should().Be("True");
    }

    [PostgresFact]
    public async Task ADirectPatchSuggestedInstead_KeepsItsId_WithTheRunsOtherEdits_AllFlagged()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var workspace = Guid.NewGuid();
        var (project, _) = await AddProjectsAsync(services, workspace);
        var document = await AddDocumentAsync(services, project);
        var section = Section(document, workspace);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(section));
        SuggestionEditDraft Draft(string block, SuggestionEditVerdict verdict, params string[] reasons) =>
            new(block, "replace", "Starter.", verdict, reasons, []);

        // As the applier does in one scope: recorded for a direct patch, then, refused as a large deletion (C7), sent as
        // a suggestion with the run's flagged edit after its own.
        var id = Guid.NewGuid();
        await using (var scope = services.CreateAsyncScope())
        {
            var repository = new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
            var suggestion = Suggestion.ForSectionRun(id, workspace, document.Id, section.Id, Guid.NewGuid(), "Pricing", "Starter only.",
                [Draft("b1", SuggestionEditVerdict.Ok)], Now);
            suggestion.MarkDirectPatch();
            await repository.AddAsync(suggestion);
            await repository.SaveChangesAsync();
            suggestion.SuggestInstead([Draft("b2", SuggestionEditVerdict.Flagged, "UnsupportedNumber")], "LargeDeletion");
            await repository.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var read = (await new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>()).GetByIdAsync(id))!;
            read.Direct.Should().BeFalse();
            read.Edits.OrderBy(e => e.Position).Select(e => (e.Position, e.Block, e.Verdict, string.Join(",", e.Reasons))).Should().Equal(
                (0, "b1", SuggestionEditVerdict.Flagged, "LargeDeletion"),
                (1, "b2", SuggestionEditVerdict.Flagged, "UnsupportedNumber,LargeDeletion"));
        }
    }

    [PostgresFact]
    public async Task AClaimAndAManualTakeover_CannotOverwriteEachOthersRequester()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        await using var worker = services.CreateAsyncScope();
        await using var api = services.CreateAsyncScope();
        var workerJobs = Jobs(worker);
        var apiJobs = Jobs(api);
        var target = Guid.NewGuid();
        var original = new UpdateJob(JobKind.RunSection, target, TriggerType.Manual, Now, Guid.NewGuid());
        await workerJobs.EnqueueAsync(original);
        var request = new UpdateJob(JobKind.RunSection, target, TriggerType.Manual, Now, Guid.NewGuid());
        var takeover = await apiJobs.EnqueueAsync(request, default, merge: false);
        takeover.RequestedByUserId.Should().Be(original.RequestedByUserId);
        takeover.MergeRequest(TriggerType.Manual, Now, request.RequestedByUserId);
        await apiJobs.SaveChangesAsync();

        original.Claim("worker");
        (await workerJobs.TrySaveChangesAsync()).Should().BeFalse("the worker read the old requester");
        var claimed = (await workerJobs.ClaimNextJobAsync("worker", JobLane.Pipeline))!;
        claimed.RequestedByUserId.Should().Be(request.RequestedByUserId);

        takeover.MergeRequest(TriggerType.Manual, Now, Guid.NewGuid());
        (await apiJobs.TrySaveChangesAsync()).Should().BeFalse("a claim wins against another takeover");
        (takeover.Status, takeover.RequestedByUserId).Should().Be((UpdateJobStatus.Running, request.RequestedByUserId));
    }

    [PostgresFact]
    public async Task ARecoveredJob_RefusesAStaleCompletionAfterTheSameWorkerClaimsItAgain()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        await using var original = services.CreateAsyncScope();
        var first = Jobs(original);
        var job = await first.EnqueueAsync(new UpdateJob(JobKind.RunSection, Guid.NewGuid(), TriggerType.Schedule, Now));
        job.Claim("worker");
        await first.SaveChangesAsync();

        // A second loop of the same processor recovers the job and claims its retry.
        await using var recovery = services.CreateAsyncScope();
        var second = Jobs(recovery);
        var retry = (await second.GetByIdAsync(job.Id))!;
        retry.RecoverFromStuck("Interrupted");
        await second.SaveChangesAsync();
        retry.Claim("worker");
        await second.SaveChangesAsync();

        // The first loop is late. Status and lock owner look unchanged, but the attempt is different.
        job.MarkDone();
        (await first.TrySaveChangesAsync()).Should().BeFalse();
        job.Status.Should().Be(UpdateJobStatus.Running);
        job.AttemptCount.Should().Be(2);
        retry.MarkDone();
        (await second.TrySaveChangesAsync()).Should().BeTrue();
    }

    [PostgresFact]
    public async Task Jobs_OneQueuedOrRunningPerKindAndTarget_EvenWhenRequestedAtOnce()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var target = Guid.NewGuid();
        var user = Guid.NewGuid();

        async Task<UpdateJob> Enqueue(JobKind kind, TriggerType trigger, DateTime at, Guid? by = null)
        {
            await using var scope = services.CreateAsyncScope();
            return await Jobs(scope).EnqueueAsync(new UpdateJob(kind, target, trigger, at, by));
        }

        var first = await Enqueue(JobKind.RunSection, TriggerType.SourceChange, Now.AddMinutes(2));
        var manual = await Enqueue(JobKind.RunSection, TriggerType.Manual, Now, user);
        manual.Id.Should().Be(first.Id);
        manual.Trigger.Should().Be(TriggerType.Manual, "a manual request takes the queued run over");
        manual.RequestedByUserId.Should().Be(user);
        manual.ScheduledFor.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
        (await Enqueue(JobKind.CheckSource, TriggerType.Schedule, Now)).Id.Should().NotBe(first.Id, "another kind is other work");

        // Claimed, it still blocks a second; done, it doesn't.
        await using (var scope = services.CreateAsyncScope())
        {
            var claimed = await Jobs(scope).ClaimNextJobAsync("worker", JobLane.Pipeline);
            claimed!.Id.Should().Be(first.Id);
        }
        (await Enqueue(JobKind.RunSection, TriggerType.Manual, Now)).Id.Should().Be(first.Id);
        await using (var scope = services.CreateAsyncScope())
        {
            var jobs = Jobs(scope);
            var running = await jobs.GetByIdAsync(first.Id);
            running!.AttemptCount.Should().Be(1, "a claim records the attempt in the same database write");
            running.Postpone(Now.AddMinutes(1));
            running.AttemptCount.Should().Be(0);
            await jobs.SaveChangesAsync();
        }
        (await database.TextAsync($"SELECT \"Status\" FROM \"UpdateJobs\" WHERE \"Id\" = '{first.Id}'")).Should().Be("Queued");

        // Many requests at once: one job.
        var other = Guid.NewGuid();
        var racing = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var scope = services.CreateAsyncScope();
            return (await Jobs(scope).EnqueueAsync(new UpdateJob(JobKind.RunSection, other, TriggerType.SourceChange, Now))).Id;
        }));
        racing.Distinct().Should().ContainSingle();
        (await database.ScalarAsync($"SELECT count(*) FROM \"UpdateJobs\" WHERE \"TargetId\" = '{other}'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task TheLimit_HoldsUnderConcurrentRequests_AndTheApiReadsTheDatabase()
    {
        await using var database = TemporaryDatabase.Create();
        var collab = new LiveCollabClient();
        await using var factory = new ArxticApiFactory(
            new()
            {
                ["ConnectionStrings:Database"] = database.ConnectionString,
                ["Database:Migrate"] = "startup"
            },
            services =>
            {
                services.AddSingleton<ICollabClient>(collab);
            },
            inMemoryUsers: false);
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry(plan: TestWorkspaces.Limited("live_sections", 2)));
        var project = (await (await alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" })).Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var created = await alice.PostAsJsonAsync("/api/workspaces/acme/documents", new { projectId = project, title = "Brief", content = new { markdown = "# Pricing\nStarter $12" } });
        var document = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/sections", new { title = $"Section {i}", placement = new { clientInserted = true } })));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(2);
        responses.Count(r => r.StatusCode == HttpStatusCode.PaymentRequired).Should().Be(3);
        (await database.ScalarAsync("SELECT count(*) FROM live_sections")).Should().Be(2);

        var sections = await alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/documents/{document}/sections");
        sections.GetArrayLength().Should().Be(2);
        var id = sections[0].GetProperty("id").GetGuid();
        (await alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{id}", new
        {
            rhythm = new { kind = "Daily", time = "06:15", timezone = "Asia/Tokyo" }
        })).EnsureSuccessStatusCode();
        (await database.TextAsync($"SELECT rhythm_time::text || ' ' || rhythm_time_zone FROM live_sections WHERE id = '{id}'"))
            .Should().Be("06:15:00 Asia/Tokyo");

        // Inputs are replaced: new rows are added, dropped ones deleted, kept ones keep their row.
        async Task<Guid> SourceAsync(string name) =>
            (await (await alice.PostAsJsonAsync($"/api/workspaces/acme/projects/{project}/sources",
                    new { connectorType = "Manual", name, connectionConfig = """{"content":"Starter $12"}""" }))
                .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pricing = await SourceAsync("Pricing");
        var changelog = await SourceAsync("Changelog");
        var upstream = sections[1].GetProperty("id").GetGuid();
        async Task<JsonElement> InputsAsync(params object[] inputs)
        {
            var response = await alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{id}", new { inputs });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        await InputsAsync(new { kind = "Source", sourceId = pricing });
        var kept = await database.TextAsync($"SELECT id::text FROM live_section_inputs WHERE source_id = '{pricing}'");
        var replaced = await InputsAsync(
            new { kind = "Source", sourceId = pricing, enabled = false },
            new { kind = "Source", sourceId = changelog },
            new { kind = "Section", sectionId = upstream });
        replaced.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("name").GetString()).Should().Equal("Pricing", "Changelog", sections[1].GetProperty("title").GetString());
        (await database.TextAsync($"SELECT id::text FROM live_section_inputs WHERE source_id = '{pricing}' AND NOT enabled")).Should().Be(kept);
        await InputsAsync(new { kind = "Source", sourceId = changelog }, new { kind = "Source", sourceId = pricing });
        (await alice.GetFromJsonAsync<JsonElement>($"/api/workspaces/acme/sections/{id}")).GetProperty("inputs").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString()).Should().Equal(["Changelog", "Pricing"], "their order says which one counts");
        await InputsAsync(new { kind = "Section", sectionId = upstream });
        (await database.ScalarAsync($"SELECT count(*) FROM live_section_inputs WHERE section_id = '{id}'")).Should().Be(1);
        (await alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{upstream}", new { inputs = new[] { new { kind = "Section", sectionId = id } } }))
            .StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "the cycle check reads the stored edges");
        (await alice.DeleteAsync($"/api/workspaces/acme/sections/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await database.ScalarAsync("SELECT count(*) FROM live_sections")).Should().Be(1);
    }

    [PostgresFact]
    public async Task TwoRequestsThatEachAddHalfOfACycle_CantBothPass()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new ArxticApiFactory(
            new() { ["ConnectionStrings:Database"] = database.ConnectionString, ["Database:Migrate"] = "startup" },
            services =>
            {
                services.AddSingleton<ICollabClient>(new LiveCollabClient());
            },
            inMemoryUsers: false);
        var alice = factory.SignedIn("user|alice", "Alice", TestWorkspaces.TeamEntry());
        var project = (await (await alice.PostAsJsonAsync("/api/workspaces/acme/projects", new { name = "Roadmap" })).Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var document = (await (await alice.PostAsJsonAsync("/api/workspaces/acme/documents",
                new { projectId = project, title = "Brief", content = new { markdown = "# Pricing\nStarter $12" } })).Content
            .ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        async Task<Guid> NewSection() => (await (await alice.PostAsJsonAsync($"/api/workspaces/acme/documents/{document}/sections",
            new { title = "S", placement = new { clientInserted = true } })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        for (var round = 0; round < 15; round++)
        {
            var a = await NewSection();
            var b = await NewSection();
            var both = await Task.WhenAll(
                alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{a}", new { inputs = new[] { new { kind = "Section", sectionId = b } } }),
                alice.PutAsJsonAsync($"/api/workspaces/acme/sections/{b}", new { inputs = new[] { new { kind = "Section", sectionId = a } } }));
            both.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity], $"round {round}");
        }
        (await database.ScalarAsync("""
            SELECT count(*) FROM live_section_inputs x JOIN live_section_inputs y
              ON x.upstream_section_id = y.section_id AND y.upstream_section_id = x.section_id
            """)).Should().Be(0, "no cycle is stored");
    }

    [PostgresFact]
    public async Task OrphanedSuggestions_AreThoseTheStoredProjectionNoLongerLists_AfterTheMargin()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var document = await AddDocumentAsync(services, project);
        var lagging = await AddDocumentAsync(services, project);
        var section = Section(document, project.WorkspaceId);
        var other = Section(lagging, project.WorkspaceId);
        Suggestion Pending(LiveSection s) => Suggestion.ForSectionRun(Guid.NewGuid(), project.WorkspaceId, s.DocumentId, s.Id, Guid.NewGuid(), "Section",
            "Prices rose.", [new SuggestionEditDraft("b1", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])], Now.AddMinutes(-10));
        var (kept, orphaned, tooSoon) = (Pending(section), Pending(section), Pending(other));
        var resolved = Pending(section);
        resolved.ResolveBlocks(accept: false, ["b1"], [], Guid.NewGuid(), Now);
        await AddAsync<LiveSectionsDbContext>(services, db =>
        {
            db.Sections.AddRange(section, other);
            db.Suggestions.AddRange(kept, orphaned, tooSoon, resolved);
        });
        var listed = "{\"v\":1,\"suggestions\":[{\"id\":\"" + kept.Id + "\",\"sectionId\":\"" + section.Id + "\",\"blocks\":[\"b1\"]}]}";
        await database.ExecuteAsync(ProjectionSql(document, Now, section.Id).Replace("'{\"v\":1}'", "'" + listed + "'"));
        await database.ExecuteAsync(ProjectionSql(lagging, Now.AddMinutes(-9).AddSeconds(-30), other.Id));

        await using var scope = services.CreateAsyncScope();
        var found = await new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>())
            .ListOrphanedAsync(TimeSpan.FromMinutes(1), 100);

        found.Select(s => s.Id).Should().Equal([orphaned.Id], "listed suggestions stay, and a projection stored within a minute may lag");
    }

    [PostgresFact]
    public async Task WaitingSuggestions_AreByDocument_OutsideTheTrash_WithWhatTheStoredProjectionSaysTheyChange()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var (quiet, busy, trashed) = (await AddDocumentAsync(services, project), await AddDocumentAsync(services, project), await AddDocumentAsync(services, project));
        await database.ExecuteAsync($"UPDATE documents SET deleted_at = now() WHERE id = '{trashed.Id}'");
        Suggestion Waiting(Document document, int minutes, params string[] blocks)
        {
            var suggestion = Suggestion.ForAuthor(Guid.NewGuid(), project.WorkspaceId, document.Id, null, SuggestionAuthorKind.Agent, Guid.NewGuid(),
                "Claude", "Prices rose.", [new SuggestionEditDraft("b1", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])], Now.AddMinutes(minutes));
            if (blocks.Length > 0)
                suggestion.RecordPatch([0], direct: false, [0], new Dictionary<int, string>(), blocks, Now.AddMinutes(minutes));
            return suggestion;
        }
        var (old, newest, middle) = (Waiting(busy, -30, "b1"), Waiting(busy, -1, "b2"), Waiting(quiet, -10, "b1"));
        await AddAsync<LiveSectionsDbContext>(services, db =>
            db.Suggestions.AddRange(old, newest, middle, Waiting(trashed, -1, "b1"), Waiting(busy, 0)));
        string Change(Guid id, string block) =>
            $$"""{"suggestionId":"{{id}}","block":"{{block}}","type":"paragraph","op":"change","words":[{"op":"equal","text":"Starter is $"},{"op":"insert","text":"15"}]}""";
        var changes = string.Join(",", Change(old.Id, "b1"), Change(Guid.NewGuid(), "b1"), Change(newest.Id, "b2"), Change(old.Id, "b3"));
        await database.ExecuteAsync(ProjectionSql(busy, Now, Guid.NewGuid()).Replace("'{\"v\":1}'", "'{\"v\":1,\"changes\":[" + changes + "]}'"));
        await database.ExecuteAsync(ProjectionSql(quiet, Now, Guid.NewGuid()));

        await using var scope = services.CreateAsyncScope();
        var suggestions = new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());

        (await suggestions.CountWaitingAsync(project.WorkspaceId, [])).Should().Be(3);
        (await suggestions.CountWaitingAsync(project.WorkspaceId, [busy.Id])).Should().Be(1, "a document the reader can't open is left out");
        (await suggestions.CountWaitingAsync(Guid.NewGuid(), [])).Should().Be(0);
        (await suggestions.ListWaitingAsync(project.WorkspaceId, [], 100)).Select(s => s.Id).Should().Equal(old.Id, newest.Id, middle.Id);
        (await suggestions.ListWaitingAsync(project.WorkspaceId, [busy.Id], 100)).Select(s => s.Id).Should().Equal(middle.Id);
        (await suggestions.ListWaitingAsync(project.WorkspaceId, [], 1)).Single().Edits.Should().ContainSingle();
        var found = await suggestions.ListChangesAsync([old.Id, newest.Id, middle.Id]);
        found[old.Id].Select(c => c.Block).Should().Equal("b1", "b3");
        found[newest.Id].Single().Words.Should().Equal(new WordChange("equal", "Starter is $"), new WordChange("insert", "15"));
        found[middle.Id].Should().BeEmpty();
    }

    [PostgresFact]
    public async Task UnsettledSuggestions_AreTheAgentsAndAssistantsWithNoBlocks_ThatTheStoredProjectionLists()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var document = await AddDocumentAsync(services, project);
        var section = Section(document, project.WorkspaceId);
        Suggestion By(SuggestionAuthorKind kind) => kind == SuggestionAuthorKind.Section
            ? Suggestion.ForSectionRun(Guid.NewGuid(), project.WorkspaceId, document.Id, section.Id, Guid.NewGuid(), "Section",
                "Prices rose.", [new SuggestionEditDraft("b1", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])], Now.AddMinutes(-10))
            : Suggestion.ForAuthor(Guid.NewGuid(), project.WorkspaceId, document.Id, section.Id, kind, Guid.NewGuid(), "Claude",
                "Prices rose.", [new SuggestionEditDraft("b1", "replace", "Starter is $15", SuggestionEditVerdict.Ok, [], [])], Now.AddMinutes(-10));
        var (agent, assistant, run, unlisted, recorded) =
            (By(SuggestionAuthorKind.Agent), By(SuggestionAuthorKind.Assistant), By(SuggestionAuthorKind.Section), By(SuggestionAuthorKind.Agent),
                By(SuggestionAuthorKind.Agent));
        recorded.RecordPatch([0], direct: false, [0], new Dictionary<int, string>(), ["b1"], Now.AddMinutes(-10));
        await AddAsync<LiveSectionsDbContext>(services, db =>
        {
            db.Sections.Add(section);
            db.Suggestions.AddRange(agent, assistant, run, unlisted, recorded);
        });
        var listed = string.Join(",", new[] { agent, assistant, run, recorded }.Select(x => "{\"id\":\"" + x.Id + "\",\"blocks\":[\"b1\"]}"));
        await database.ExecuteAsync(ProjectionSql(document, Now, section.Id).Replace("'{\"v\":1}'", "'{\"v\":1,\"suggestions\":[" + listed + "]}'"));

        await using var scope = services.CreateAsyncScope();
        var repository = new SuggestionRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
        (await repository.ListUnsettledAsync(TimeSpan.FromMinutes(1), 100)).Select(x => x.Id).Should().BeEquivalentTo(
            [agent.Id, assistant.Id], "a section run's has its own settling, one the document doesn't list is an orphan, and one with blocks is settled");
        (await repository.ListUnsettledAsync(TimeSpan.FromMinutes(20), 100)).Should().BeEmpty("the projection may lag within the margin");
    }

    [PostgresFact]
    public async Task ANodeDeletedMomentsAfterItsPlacement_IsReportedOnceTheMarginHasPassed()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var document = await AddDocumentAsync(services, project);
        var quick = Section(document, project.WorkspaceId, placedAt: Now.AddSeconds(-10));
        var waiting = Section(document, project.WorkspaceId, placedAt: Now.AddSeconds(5));
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.AddRange(quick, waiting));
        await database.ExecuteAsync(ProjectionSql(document, Now)); // stored once, 10 s after the placement, without it

        await using var scope = services.CreateAsyncScope();
        (await Repository(scope).ListPlacementChangesAsync(Now.AddSeconds(-30), Now.AddHours(-1), 100))
            .Should().BeEmpty("within the margin the projection may predate the placement");
        (await Repository(scope).ListPlacementChangesAsync(Now.AddSeconds(20), Now.AddHours(-1), 100))
            .Should().Equal([new SectionPlacement(quick.Id, false)], "a projection older than the placement never detaches it");
    }

    [PostgresFact]
    public async Task TwoWritersRecordingTheSameItem_BothSucceed_AndItIsRecordedOnce()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var document = await AddDocumentAsync(services, project);
        var (a, b) = (Source(project), Source(project));
        await AddAsync<SourcesDbContext>(services, db => db.Sources.AddRange(a, b));
        var section = Section(document, project.WorkspaceId, a, b);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(section));

        // Two sources of one section list the same entry, and their checks record it at the same moment.
        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async n =>
        {
            await using var scope = services.CreateAsyncScope();
            var source = n % 2 == 0 ? a : b;
            return await Repository(scope).AddItemsAsync(section.Id, [
                new LiveSectionItem(section.Id, source.Id, "shared", "Shared", "https://example.com/shared", DateTimeOffset.UtcNow, SectionItemState.Pending, Now),
                new LiveSectionItem(section.Id, source.Id, $"own-{n % 2}", null, null, null, SectionItemState.Pending, Now)
            ]);
        }));

        counts.Sum().Should().Be(3, "each key once");
        (await database.ScalarAsync($"SELECT count(*) FROM live_section_items WHERE section_id = '{section.Id}'")).Should().Be(3);
        await using var read = services.CreateAsyncScope();
        (await Repository(read).ListItemsAsync(section.Id)).Single(i => i.ItemKey == "shared").Title.Should().Be("Shared");
    }

    [PostgresFact]
    public async Task TwoWritersOfOneSection_CantBothWin()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (project, _) = await AddProjectsAsync(services, Guid.NewGuid());
        var document = await AddDocumentAsync(services, project);
        var section = Section(document, project.WorkspaceId);
        await AddAsync<LiveSectionsDbContext>(services, db => db.Sections.Add(section));

        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        var mine = await Repository(first).GetByIdAsync(section.Id);
        var theirs = await Repository(second).GetByIdAsync(section.Id);
        theirs!.MarkInputsChanged(TriggerType.SourceChange, Now, TimeSpan.Zero);
        await Repository(second).SaveChangesAsync();

        mine!.TakePendingInputs().Should().BeNull("it read the section before the change");
        mine.StartRun(Now);
        await FluentActions.Invoking(() => Repository(first).SaveChangesAsync()).Should().ThrowAsync<Arxtic.Application.Common.ConflictException>();
        mine.InputsChangedAt.Should().NotBeNull("the conflict reloaded the section, with the change");

        // Taking it again on the fresh copy works: the change isn't lost.
        mine.TakePendingInputs().Should().NotBeNull();
        mine.StartRun(Now);
        await Repository(first).SaveChangesAsync();
        (await database.TextAsync($"SELECT inputs_changed_at IS NULL FROM live_sections WHERE id = '{section.Id}'")).Should().Be("True");
    }

    [PostgresFact]
    public async Task FinishedJobsAndRuns_ArePruned_KeepingTheLatest()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        await database.ExecuteAsync($"""
            INSERT INTO "UpdateJobs" ("Id", "Kind", "TargetId", "Trigger", "ScheduledFor", "Status", "AttemptCount", "MaxAttempts", "CreatedAtUtc", "Postponements")
            VALUES (gen_random_uuid(), 'RunSection', '{target}', 'Schedule', now(), 'Done', 1, 3, now() - interval '40 days', 0),
                   (gen_random_uuid(), 'RunSection', '{target}', 'Schedule', now(), 'Failed', 3, 3, now() - interval '35 days', 0),
                   (gen_random_uuid(), 'RunSection', '{target}', 'Schedule', now(), 'Done', 1, 3, now() - interval '31 days', 0),
                   (gen_random_uuid(), 'RunSection', '{target}', 'Schedule', now(), 'Done', 1, 3, now() - interval '1 day', 0),
                   (gen_random_uuid(), 'CheckSource', '{target}', 'Schedule', now(), 'Done', 1, 3, now() - interval '40 days', 0),
                   (gen_random_uuid(), 'RunSection', '{other}', 'Schedule', now(), 'Done', 1, 3, now() - interval '40 days', 0);
            INSERT INTO section_runs (id, section_id, trigger, status, prompt_tokens, output_tokens, started_at, completed_at)
            VALUES (gen_random_uuid(), '{target}', 'Schedule', 'NoChange', 0, 0, now() - interval '40 days', now() - interval '40 days'),
                   (gen_random_uuid(), '{target}', 'Schedule', 'NoChange', 0, 0, now() - interval '31 days', now() - interval '31 days'),
                   (gen_random_uuid(), '{other}', 'Schedule', 'NoChange', 0, 0, now() - interval '40 days', now() - interval '40 days');
            """);

        await using var scope = services.CreateAsyncScope();
        var cutoff = DateTime.UtcNow.AddDays(-30);
        (await Jobs(scope).PruneFinishedAsync(cutoff)).Should().Be(3, "the three old ones of the target that have a newer one");
        (await new SectionRunRepository(scope.ServiceProvider.GetRequiredService<PipelineDbContext>()).PruneAsync(cutoff)).Should().Be(1);
        (await database.ScalarAsync($"SELECT count(*) FROM \"UpdateJobs\" WHERE \"TargetId\" = '{target}'")).Should().Be(2, "the latest RunSection and the only CheckSource");
        (await database.ScalarAsync($"SELECT count(*) FROM \"UpdateJobs\" WHERE \"TargetId\" = '{other}'")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM section_runs")).Should().Be(2);
    }

    [PostgresFact]
    public async Task TheJobQueue_IsCountedByKind_InOneQuery()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        await database.ExecuteAsync("""
            INSERT INTO "UpdateJobs" ("Id", "Kind", "TargetId", "Trigger", "ScheduledFor", "Status", "AttemptCount", "MaxAttempts", "CreatedAtUtc", "Postponements")
            VALUES (gen_random_uuid(), 'CheckSource', gen_random_uuid(), 'Schedule', '2026-12-10 11:55:00+00', 'Queued', 0, 3, now(), 0),
                   (gen_random_uuid(), 'CheckSource', gen_random_uuid(), 'Schedule', '2026-12-10 11:59:00+00', 'Queued', 1, 3, now(), 0),
                   (gen_random_uuid(), 'CheckSource', gen_random_uuid(), 'Schedule', '2026-12-10 12:10:00+00', 'Queued', 1, 3, now(), 0),
                   (gen_random_uuid(), 'CheckSource', gen_random_uuid(), 'Schedule', '2026-12-10 11:00:00+00', 'Queued', 3, 3, now(), 0),
                   (gen_random_uuid(), 'RunSection', gen_random_uuid(), 'Manual', '2026-12-10 11:58:00+00', 'Running', 1, 3, now(), 0),
                   (gen_random_uuid(), 'RunSection', gen_random_uuid(), 'Manual', '2026-12-10 11:58:00+00', 'Done', 1, 3, now(), 0),
                   (gen_random_uuid(), 'EmbedSnapshot', gen_random_uuid(), 'SourceChange', '2026-12-10 11:00:00+00', 'Failed', 3, 3, now(), 0);
            """);

        await using var scope = services.CreateAsyncScope();
        var counts = await Jobs(scope).CountQueueAsync(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));

        counts.Should().BeEquivalentTo(new[]
        {
            new JobQueueCount(JobKind.CheckSource, 2, 1, 0, new DateTime(2026, 12, 10, 11, 55, 0, DateTimeKind.Utc)),
            new JobQueueCount(JobKind.RunSection, 0, 0, 1, null),
        }, "a job out of attempts isn't due (no worker claims it), and finished jobs aren't counted");
    }

    [PostgresFact]
    public async Task TheDeletionLedger_StartsAdds_LosesAnAddToAReset_AndGoesWithTheSectionsRuns()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (section, other) = (Guid.NewGuid(), Guid.NewGuid());

        await using (var scope = services.CreateAsyncScope())
        {
            var ledgers = new SectionDeletionLedgerRepository(scope.ServiceProvider.GetRequiredService<PipelineDbContext>());
            (await ledgers.GetAsync(section)).Should().BeNull();
            await ledgers.AddDeletedAsync(section, 5, Now);
            (await ledgers.GetAsync(section)).Should().BeNull("an add without a ledger does nothing: a review reset it");

            await ledgers.StartAsync(section, 100, 30, Now.AddMinutes(-2));
            await ledgers.AddDeletedAsync(section, 12, Now);
            await ledgers.AddDeletedAsync(section, 0, Now.AddMinutes(1));
            var ledger = await ledgers.GetAsync(section);
            (ledger!.BaselineWords, ledger.DeletedWords).Should().Be((100, 42));
            ledger.Since.Should().BeCloseTo(Now.AddMinutes(-2), TimeSpan.FromMilliseconds(1));
            ledger.UpdatedAt.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1), "an add of nothing writes nothing");
            ledger.MaxDeletionShare(0.4, 58).Should().BeApproximately(0, 1e-9, "40 of 100 allowed, 42 gone");

            await ledgers.StartAsync(section, 80, 4, Now);
            (await ledgers.GetAsync(section))!.Should().Match<SectionDeletionLedger>(l => l.BaselineWords == 80 && l.DeletedWords == 4);
            await ledgers.StartAsync(other, 10, 0, Now);

            await ledgers.ResetAsync([section]);
            (await ledgers.GetAsync(section)).Should().BeNull();
            (await ledgers.GetAsync(other)).Should().NotBeNull();
            await new SectionRunRepository(scope.ServiceProvider.GetRequiredService<PipelineDbContext>()).DeleteBySectionsAsync([other]);
        }
        (await database.ScalarAsync("SELECT count(*) FROM section_deletion_ledger")).Should().Be(0, "a deleted section's ledger goes with its runs");
    }

    [PostgresFact]
    public async Task TheDocumentDeletionLedger_StartsAdds_AndLosesAnAddToAReset()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (document, other) = (Guid.NewGuid(), Guid.NewGuid());

        await using var scope = services.CreateAsyncScope();
        var ledgers = new DocumentDeletionLedgerRepository(scope.ServiceProvider.GetRequiredService<PipelineDbContext>());
        await ledgers.AddDeletedAsync(document, 5, Now);
        (await ledgers.GetAsync(document)).Should().BeNull("an add without a ledger does nothing: a review reset it");

        await ledgers.StartAsync(document, 100, 30, Now.AddMinutes(-2));
        await ledgers.AddDeletedAsync(document, 12, Now);
        var ledger = await ledgers.GetAsync(document);
        (ledger!.BaselineWords, ledger.DeletedWords).Should().Be((100, 42));
        ledger.Since.Should().BeCloseTo(Now.AddMinutes(-2), TimeSpan.FromMilliseconds(1));
        ledger.MaxDeletionShare(0.4, 58).Should().BeApproximately(0, 1e-9, "40 of 100 allowed, 42 gone");
        await ledgers.StartAsync(document, 80, 4, Now);
        (await ledgers.GetAsync(document))!.Should().Match<DocumentDeletionLedger>(l => l.BaselineWords == 80 && l.DeletedWords == 4);
        await ledgers.StartAsync(other, 10, 0, Now);

        await ledgers.ResetAsync(document);
        (await ledgers.GetAsync(document)).Should().BeNull();
        (await ledgers.GetAsync(other)).Should().NotBeNull();
    }

    // ---- helpers ----

    /// <summary>A workspace's own templates (C14.1): content and sections as jsonb, newest first, per workspace.</summary>
    [PostgresFact]
    public async Task WorkspaceTemplates_KeepTheirContent_AndStayInTheirWorkspace()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        var (acme, other) = (Guid.NewGuid(), Guid.NewGuid());
        var content = """{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Plans — €12"}]}]}""";
        var sections = """[{"ref":"a","title":"Pricing","mode":"KeepCurrent","inputs":[]}]""";
        var first = new WorkspaceTemplate(acme, "Brief", "First", "A brief.", content, sections, Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(-2));
        var second = new WorkspaceTemplate(acme, "Status", null, null, content, "[]", null, Guid.NewGuid(), Now.AddMinutes(-1));
        var theirs = new WorkspaceTemplate(other, "Theirs", null, null, content, "[]", null, Guid.NewGuid(), Now);
        await AddAsync<LiveSectionsDbContext>(services, db => db.WorkspaceTemplates.AddRange(first, second, theirs));

        await using (var scope = services.CreateAsyncScope())
        {
            var templates = new WorkspaceTemplateRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
            var list = await templates.ListAsync(acme);
            list.Select(t => t.Name).Should().Equal("Status", "Brief");
            list[1].Sections.Should().Contain("\"title\": \"Pricing\"", "jsonb keeps the sections as written, spaced");
            (await templates.CountAsync(acme)).Should().Be(2);
            (await templates.GetAsync(other, first.Id)).Should().BeNull("another workspace's template is not found");
            var stored = (await templates.GetAsync(acme, first.Id))!;
            JsonDocument.Parse(stored.Content).RootElement.GetProperty("content")[0].GetProperty("content")[0].GetProperty("text")
                .GetString().Should().Be("Plans — €12");
            (stored.Brief, stored.Description).Should().Be(("A brief.", "First"));
            stored.Describe("Weekly brief", "", Now);
            await templates.SaveChangesAsync();
            await templates.DeleteAsync((await templates.GetAsync(acme, second.Id))!);
        }
        await using (var scope = services.CreateAsyncScope())
        {
            var templates = new WorkspaceTemplateRepository(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());
            (await templates.ListAsync(acme)).Select(t => (t.Name, t.Description)).Should().Equal(("Weekly brief", ""));
            (await templates.DeleteByWorkspaceAsync(acme)).Should().Be(1);
            (await templates.ListAsync(other)).Should().ContainSingle();
        }
    }

    private static async Task<ServiceProvider> MigratedAsync(TemporaryDatabase database)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString })
            .Build();
        var services = new ServiceCollection().AddLogging().AddArxticDatabase(configuration).BuildServiceProvider();
        await database.MigrateAsync();
        return services;
    }

    private static LiveSectionRepository Repository(AsyncServiceScope scope) =>
        new(scope.ServiceProvider.GetRequiredService<LiveSectionsDbContext>());

    private static UpdateJobRepository Jobs(AsyncServiceScope scope) =>
        new(scope.ServiceProvider.GetRequiredService<PipelineDbContext>(), NullLogger<UpdateJobRepository>.Instance);

    private static async Task AddAsync<TContext>(ServiceProvider services, Action<TContext> add) where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        add(db);
        await db.SaveChangesAsync();
    }

    private static async Task<(Project Live, Project Archived)> AddProjectsAsync(ServiceProvider services, Guid workspace)
    {
        var live = new Project("Roadmap", workspace, Guid.NewGuid());
        var archived = new Project("Old", workspace, Guid.NewGuid());
        archived.Archive();
        await AddAsync<ProjectsDbContext>(services, db => db.Projects.AddRange(live, archived));
        return (live, archived);
    }

    private static async Task<Document> AddDocumentAsync(ServiceProvider services, Project project, bool trash = false)
    {
        var document = new Document(project.WorkspaceId, project.Id, "Brief", Guid.NewGuid());
        if (trash)
            document.MoveToTrash(DateTime.UtcNow);
        await AddAsync<DocumentsDbContext>(services, db => db.Documents.Add(document));
        return document;
    }


    private static Source Source(Project project) =>
        new(project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");

    private static LiveSection Section(Document document, Guid workspace, params Source[] reads) =>
        Section(document, workspace, Now, null, reads);

    private static LiveSection Section(Document document, Guid workspace, DateTime? placedAt, DateTime? createdAt = null, params Source[] reads)
    {
        var section = new LiveSection(document.Id, workspace, "Section", "Keep it current", LiveSectionMode.KeepCurrent,
            ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, Guid.NewGuid(), createdAt ?? Now, placedAt);
        section.SetInputs(reads.Select(s => new SectionInputSpec(SectionInputKind.Source, s.Id)).ToList(), Now);
        return section;
    }

    private static string ProjectionSql(Document document, DateTime updatedAt, params Guid[] sections) => $"""
        INSERT INTO document_projections (document_id, state_hash, projection, markdown, plain_text, search_vector, section_ids, word_count, updated_at)
        VALUES ('{document.Id}', 'hash', '{"{"}"v":1{"}"}', '', '', to_tsvector('simple', ''),
                ARRAY[{string.Join(",", sections.Select(s => $"'{s}'::uuid"))}]::uuid[], 0, '{updatedAt:O}')
        """;
}
