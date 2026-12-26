using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The live section routes (CONTRACTS C12) in memory: Members create, change, run and delete sections; Viewers only
/// read; another workspace's sections are not found; placement goes through the collab service; inputs stay in the
/// workspace and upstream dependencies can't make a cycle; the <c>live_sections</c> limit is enforced.
/// </summary>
public sealed class LiveSectionsApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task AMember_WrapsBlocksInASection_TitledByItsHeading_AndItsFirstFillIsQueued()
    {
        var doc = await _h.CreateDocumentAsync();
        var blocks = _h.Collab.BlockIds(doc);
        var source = _h.AddSource();

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/sections"), new
        {
            instruction = "Table of plans and prices",
            inputs = new[] { new { kind = "Source", sourceId = source.Id } },
            placement = new { wrapBlocks = blocks.Take(2) }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var section = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = section.GetProperty("id").GetGuid();
        response.Headers.Location!.ToString().Should().Be(_h.Url($"sections/{id}"));
        section.GetProperty("documentId").GetGuid().Should().Be(doc);
        section.GetProperty("title").GetString().Should().Be("Pricing");
        section.GetProperty("mode").GetString().Should().Be("KeepCurrent");
        section.GetProperty("changes").GetString().Should().Be("AskFirst");
        section.GetProperty("rhythm").GetProperty("kind").GetString().Should().Be("OnChange");
        section.GetProperty("rhythm").GetProperty("timezone").GetString().Should().Be("UTC");
        section.GetProperty("addPosition").GetString().Should().Be("Top");
        section.GetProperty("status").GetString().Should().Be("Active");
        section.GetProperty("state").GetString().Should().Be("UpToDate");
        section.GetProperty("stateReason").ValueKind.Should().Be(JsonValueKind.Null);
        section.GetProperty("pendingSuggestionIds").GetArrayLength().Should().Be(0);
        var input = section.GetProperty("inputs").EnumerateArray().Single();
        input.GetProperty("kind").GetString().Should().Be("Source");
        input.GetProperty("sourceId").GetGuid().Should().Be(source.Id);
        input.GetProperty("name").GetString().Should().Be("Pricing page");
        input.GetProperty("enabled").GetBoolean().Should().BeTrue();

        _h.Collab.Calls.Should().Contain($"live-section {doc} {id} wrap 2");
        _h.Collab.BlockIds(doc, id).Should().Equal(blocks.Take(2));
        var job = _h.Jobs.Of(JobKind.RunSection, id).Should().ContainSingle().Subject;
        job.Trigger.Should().Be(TriggerType.FirstFill);
        job.RequestedByUserId.Should().Be(_h.Member.Id);
        _h.Store.Sections.Single().PlacedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ANewSection_GoesAfterABlockOrAtTheEnd_WithAPlaceholder_AndNoInputsMeansNoRun()
    {
        var doc = await _h.CreateDocumentAsync();
        var first = _h.Collab.BlockIds(doc)[0];

        var after = await _h.CreateSectionAsync(doc, new { title = "Shipped", mode = "AddItems", addPosition = "Bottom", placement = new { afterBlock = first } });
        var atEnd = await _h.CreateSectionAsync(doc, new { });

        after.GetProperty("title").GetString().Should().Be("Shipped");
        after.GetProperty("addPosition").GetString().Should().Be("Bottom");
        atEnd.GetProperty("title").GetString().Should().Be("Live section");
        var projection = _h.Collab.ProjectionOf(doc);
        projection.Sections.Select(s => s.SectionId).Should().Equal(after.GetProperty("id").GetGuid(), atEnd.GetProperty("id").GetGuid());
        _h.Collab.MarkdownOf(doc, atEnd.GetProperty("id").GetGuid()).Should().Be("_Arxtic fills this in._");
        _h.Jobs.Jobs.Should().BeEmpty("a section without inputs has nothing to fill it from");
    }

    [Fact]
    public async Task ASectionTheEditorInserts_IsntPlacedByTheApi_AndFillsAMomentLater()
    {
        var doc = await _h.CreateDocumentAsync();
        var source = _h.AddSource();

        var section = await _h.CreateSectionAsync(doc, new
        {
            title = "Pricing",
            rhythm = new { kind = "Weekly", time = "09:00", weekday = "Monday", timezone = "Europe/Berlin" },
            inputs = new[] { new { kind = "Source", sourceId = source.Id } },
            placement = new { clientInserted = true }
        });

        _h.Collab.Calls.Should().NotContain(c => c.StartsWith("live-section", StringComparison.Ordinal));
        var rhythm = section.GetProperty("rhythm");
        rhythm.GetProperty("time").GetString().Should().Be("09:00");
        rhythm.GetProperty("weekday").GetString().Should().Be("Monday");
        rhythm.GetProperty("timezone").GetString().Should().Be("Europe/Berlin");
        _h.Store.Sections.Single().PlacedAt.Should().BeNull();
        _h.Jobs.Jobs.Single().ScheduledFor.Should().BeAfter(DateTime.UtcNow.AddSeconds(2));
    }

    [Fact]
    public async Task APlacementTheCollabServiceRefuses_IsAProblem_AndLeavesNoSection()
    {
        var doc = await _h.CreateDocumentAsync();
        var source = _h.AddSource();

        var missing = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/sections"),
            new { inputs = new[] { new { kind = "Source", sourceId = source.Id } }, placement = new { wrapBlocks = new[] { "no-such-block" } } });
        missing.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("document-conflict");

        var blocks = _h.Collab.BlockIds(doc);
        var apart = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/sections"),
            new { placement = new { wrapBlocks = new[] { blocks[0], blocks[2] } } });
        apart.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await apart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("invalid-content");

        _h.Store.Sections.Should().BeEmpty("a refusal removes the section");
        _h.Jobs.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task APlacementTheCollabServiceDidntAnswer_KeepsTheSectionUnplaced_ForTheSweep()
    {
        var doc = await _h.CreateDocumentAsync();
        var source = _h.AddSource();
        _h.Collab.FailNext["AddLiveSection"] = new CollabUnavailableException("The collab service answered 503.");

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/sections"),
            new { inputs = new[] { new { kind = "Source", sourceId = source.Id } } });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        var section = _h.Store.Sections.Should().ContainSingle("the node may have gone in").Subject;
        section.PlacedAt.Should().BeNull();
        _h.Jobs.Of(JobKind.RunSection, section.Id).Should().ContainSingle("its first fill waits for the node")
            .Which.Trigger.Should().Be(TriggerType.FirstFill);
    }

    [Fact]
    public async Task BadRequests_AreRefused()
    {
        var doc = await _h.CreateDocumentAsync();
        var client = _h.As(_h.Member);
        var foreign = _h.AddSource("Theirs", _h.Elsewhere);
        var blocks = _h.Collab.BlockIds(doc);

        async Task Expect(object body, HttpStatusCode status)
        {
            var response = await client.PostAsJsonAsync(_h.Url($"documents/{doc}/sections"), body);
            response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        }

        await Expect(new { inputs = new[] { new { kind = "Source", sourceId = foreign.Id } } }, HttpStatusCode.BadRequest);
        await Expect(new { inputs = new[] { new { kind = "Section", sectionId = Guid.NewGuid() } } }, HttpStatusCode.BadRequest);
        await Expect(new { inputs = new[] { new { kind = "Source" } } }, HttpStatusCode.BadRequest);
        await Expect(new { rhythm = new { kind = "Daily" } }, HttpStatusCode.BadRequest);
        await Expect(new { rhythm = new { kind = "Daily", time = "9am" } }, HttpStatusCode.BadRequest);
        await Expect(new { rhythm = new { kind = "Daily", time = "09:00", timezone = "Mars/Base" } }, HttpStatusCode.BadRequest);
        await Expect(new { instruction = new string('x', 2001) }, HttpStatusCode.BadRequest);
        await Expect(new { placement = new { afterBlock = blocks[0], clientInserted = true } }, HttpStatusCode.BadRequest);
        await Expect(new { mode = "Sometimes" }, HttpStatusCode.BadRequest);
        _h.Store.Sections.Should().BeEmpty();
    }

    [Fact]
    public async Task Viewers_OnlyRead_AndOtherWorkspacesDontFindIt()
    {
        var doc = await _h.CreateDocumentAsync();
        var section = (await _h.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var viewer = _h.As(_h.Viewer);
        var outsider = _h.As(_h.Outsider);

        (await viewer.GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}/sections"))).GetArrayLength().Should().Be(1);
        (await viewer.GetAsync(_h.Url($"sections/{section}"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetAsync(_h.Url($"sections/{section}/runs"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.PostAsJsonAsync(_h.Url($"documents/{doc}/sections"), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PutAsJsonAsync(_h.Url($"sections/{section}"), new { title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync(_h.Url($"sections/{section}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.DeleteAsync(_h.Url($"sections/{section}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await outsider.GetAsync(_h.Url($"sections/{section}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetAsync(_h.Url($"sections/{section}", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.PutAsJsonAsync(_h.Url($"sections/{section}", _h.Other), new { title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.DeleteAsync(_h.Url($"sections/{section}", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.GetAsync(_h.Url($"documents/{doc}/sections", _h.Other))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await outsider.PostAsJsonAsync(_h.Url($"documents/{doc}/sections", _h.Other), new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _h.Store.Sections.Single().Title.Should().Be("Pricing");
    }

    [Fact]
    public async Task ATrashedDocument_TakesNoNewSections_AndItsSectionsDontChange()
    {
        var doc = await _h.CreateDocumentAsync();
        var section = (await _h.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        (await _h.As(_h.Member).DeleteAsync(_h.Url($"documents/{doc}"))).EnsureSuccessStatusCode();

        (await _h.As(_h.Member).PostAsJsonAsync(_h.Url($"documents/{doc}/sections"), new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{section}"), new { title = "New" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _h.As(_h.Member).PostAsync(_h.Url($"sections/{section}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task TheLimit_CountsTheWorkspacesSections_ButNotDetachedOnes()
    {
        await using var limited = new LiveSectionsApiHarness();
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 1));
        var doc = await limited.CreateDocumentAsync();
        await limited.CreateSectionAsync(doc, new { title = "First" });

        var refused = await limited.As(limited.Member).PostAsJsonAsync(limited.Url($"documents/{doc}/sections"), new { title = "Second" });

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("limit-reached");
        problem.GetProperty("limit").GetString().Should().Be("live_sections");
        problem.GetProperty("max").GetInt32().Should().Be(1);
        limited.Store.Sections.Should().ContainSingle();
        limited.Collab.Calls.Count(c => c.StartsWith("live-section", StringComparison.Ordinal)).Should().Be(1, "nothing is placed past the limit");

        limited.Store.Sections.Single().Detach(DateTime.UtcNow);
        await limited.CreateSectionAsync(doc, new { title = "Second" });
    }

    [Fact]
    public async Task ANewSectionLeavesItsEntriesToItsFirstFill_ButANewInputLaterStartsFromItsSnapshot()
    {
        var doc = await _h.CreateDocumentAsync();
        var feed = _h.AddSource("Changelog");
        Snapshot(feed, "k1", "k2", "k3");

        var created = await _h.CreateSectionAsync(doc, new { mode = "AddItems", inputs = new[] { new { kind = "Source", sourceId = feed.Id } } });
        var id = created.GetProperty("id").GetGuid();

        _h.Store.Items.Where(i => i.SectionId == id).Should().BeEmpty("the first fill writes the newest of them, whether the source is new or not");
        _h.Jobs.Of(JobKind.RunSection, id).Should().ContainSingle(j => j.Trigger == TriggerType.FirstFill);

        // A source added later starts from its latest snapshot: those entries are passed over, even once that
        // snapshot is pruned and a later one lists them again.
        var blog = _h.AddSource("Blog");
        var started = Snapshot(blog, "b1", "b2");
        var put = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new
        {
            inputs = new[] { new { kind = "Source", sourceId = feed.Id }, new { kind = "Source", sourceId = blog.Id } }
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        _h.Store.Items.Where(i => i.SectionId == id).Select(i => (i.ItemKey, i.State)).Should().BeEquivalentTo(
            [("b1", SectionItemState.Skipped), ("b2", SectionItemState.Skipped)]);

        _h.Snapshots.Snapshots.Remove(started);
        var later = Snapshot(blog, "b1", "b2", "b3");
        using (var scope = _h.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(blog.Id, later.Id, default);
        _h.Store.Items.Where(i => i.SectionId == id && i.State == SectionItemState.Pending).Select(i => i.ItemKey).Should().Equal("b3");
    }

    private Arxtic.Domain.Sources.SourceSnapshot Snapshot(Arxtic.Domain.Sources.Source source, params string[] keys)
    {
        var snapshot = Arxtic.Domain.Sources.SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, string.Join("\n", keys), Guid.NewGuid().ToString("N"),
            null, keys, null, null, keys.Select(k => new Arxtic.Domain.Sources.SourceSnapshotItem(k, $"Item {k}", null, null, null)).ToList());
        _h.Snapshots.Snapshots.Add(snapshot);
        return snapshot;
    }

    [Fact]
    public async Task Resuming_ASectionThatCameBackPaused_StaysWithinTheLimit()
    {
        await using var limited = new LiveSectionsApiHarness();
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 1));
        var doc = await limited.CreateDocumentAsync();
        var first = (await limited.CreateSectionAsync(doc, new { title = "First" })).GetProperty("id").GetGuid();
        var back = limited.Store.Sections.Single();
        back.Detach(DateTime.UtcNow);
        await limited.CreateSectionAsync(doc, new { title = "Second" });
        back.MarkPlaced(DateTime.UtcNow, paused: true); // undo brought it back past the limit
        (await limited.As(limited.Member).GetFromJsonAsync<JsonElement>(limited.Url($"sections/{first}")))
            .GetProperty("stateReason").GetString().Should().Be(SectionStates.PlanLimit);

        var refused = await limited.As(limited.Member).PutAsJsonAsync(limited.Url($"sections/{first}"), new { status = "Active" });

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("limit").GetString().Should().Be("live_sections");
        back.Status.Should().Be(LiveSectionStatus.Paused);

        // Room again (the other one is detached): it resumes.
        limited.Store.Sections.Single(s => s.Id != first).Detach(DateTime.UtcNow);
        var resumed = await limited.As(limited.Member).PutAsJsonAsync(limited.Url($"sections/{first}"), new { status = "Active" });
        resumed.StatusCode.Should().Be(HttpStatusCode.OK);
        back.Status.Should().Be(LiveSectionStatus.Active);

        // Pausing and resuming within the limit is never refused.
        (await limited.As(limited.Member).PutAsJsonAsync(limited.Url($"sections/{first}"), new { status = "Paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await limited.As(limited.Member).PutAsJsonAsync(limited.Url($"sections/{first}"), new { status = "Active" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Updating_ChangesOnlyWhatIsGiven_AndAChangeToTheOutputRunsTheSectionAgain()
    {
        var doc = await _h.CreateDocumentAsync();
        var source = _h.AddSource();
        var id = (await _h.CreateSectionAsync(doc, new { title = "Pricing", instruction = "Plans" })).GetProperty("id").GetGuid();
        var section = _h.Store.Sections.Single();

        var renamed = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"),
            new { title = "Plans", changes = "ApplyAutomatically", rhythm = new { kind = "Daily", time = "07:30", timezone = "America/New_York" } });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await renamed.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().Should().Be("Plans");
        body.GetProperty("instruction").GetString().Should().Be("Plans");
        body.GetProperty("changes").GetString().Should().Be("ApplyAutomatically");
        body.GetProperty("rhythm").GetProperty("time").GetString().Should().Be("07:30");
        section.InputsChangedAt.Should().BeNull("nothing a run produces changed");

        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { inputs = new[] { new { kind = "Source", sourceId = source.Id } } }))
            .EnsureSuccessStatusCode();
        section.InputsChangedAt.Should().NotBeNull();
        section.InputsChangedBy.Should().Be(TriggerType.SettingsChange);
        section.InputsChangedByUserId.Should().Be(_h.Member.Id, "the run is charged to the editor");

        var paused = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { status = "Paused" });
        (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().Should().Be("Paused");
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { status = "Detached" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { title = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SendingEverySettingAsItIs_RecordsNoSettingsChange()
    {
        var doc = await _h.CreateDocumentAsync();
        var source = _h.AddSource();
        var id = (await _h.CreateSectionAsync(doc, new
        {
            title = "Pricing", instruction = "Plans", mode = "AddItems", changes = "AskFirst", addPosition = "Bottom",
            rhythm = new { kind = "Weekly", time = "09:00", weekday = "Monday", timezone = "Europe/Berlin" },
            inputs = new[] { new { kind = "Source", sourceId = source.Id } }
        })).GetProperty("id").GetGuid();
        var section = _h.Store.Sections.Single();
        section.TakePendingInputs();

        // What a form sends: every field, unchanged (the instruction with the spaces a text box may add).
        var same = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new
        {
            title = "Pricing", instruction = "Plans  ", mode = "AddItems", changes = "AskFirst", addPosition = "Bottom",
            rhythm = new { kind = "Weekly", time = "09:00", weekday = "Monday", timezone = "Europe/Berlin" },
            inputs = new[] { new { kind = "Source", sourceId = source.Id, enabled = true } }, status = "Active"
        });

        same.StatusCode.Should().Be(HttpStatusCode.OK);
        section.InputsChangedAt.Should().BeNull("no value changed, so there's nothing to run for");

        var changed = await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { title = "Pricing", instruction = "Plans and prices" });
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        section.InputsChangedBy.Should().Be(TriggerType.SettingsChange);
    }

    [Fact]
    public async Task UpstreamSections_CantMakeACycle()
    {
        var doc = await _h.CreateDocumentAsync("# A\nfacts\n# B\nmore\n# C\nsummary");
        var a = (await _h.CreateSectionAsync(doc, new { title = "A" })).GetProperty("id").GetGuid();
        var b = (await _h.CreateSectionAsync(doc, new { title = "B", inputs = new[] { new { kind = "Section", sectionId = a } } })).GetProperty("id").GetGuid();
        var c = (await _h.CreateSectionAsync(doc, new { title = "C", inputs = new[] { new { kind = "Section", sectionId = b } } })).GetProperty("id").GetGuid();

        async Task<HttpResponseMessage> Read(Guid section, Guid upstream) =>
            await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{section}"), new { inputs = new[] { new { kind = "Section", sectionId = upstream } } });

        var cycle = await Read(a, c);
        cycle.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var problem = await cycle.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("dependency-cycle");
        problem.GetProperty("sectionId").GetGuid().Should().Be(c);
        (await Read(a, a)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await Read(b, a)).StatusCode.Should().Be(HttpStatusCode.OK, "re-reading the same upstream is fine");

        // C drops B, so A may read C.
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{c}"), new { inputs = Array.Empty<object>() })).EnsureSuccessStatusCode();
        var fine = await Read(a, c);
        fine.StatusCode.Should().Be(HttpStatusCode.OK);
        (await fine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inputs")[0].GetProperty("name").GetString().Should().Be("C");
    }

    [Fact]
    public async Task ADetachedSection_CantRunOrChange_ButCanBeDeleted()
    {
        var doc = await _h.CreateDocumentAsync();
        var id = (await _h.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        _h.Store.Sections.Single().Detach(DateTime.UtcNow);

        var run = await _h.As(_h.Member).PostAsync(_h.Url($"sections/{id}/run"), null);
        run.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("section-detached");
        (await _h.As(_h.Member).PutAsJsonAsync(_h.Url($"sections/{id}"), new { title = "New" })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await _h.As(_h.Member).DeleteAsync(_h.Url($"sections/{id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _h.Store.Sections.Should().BeEmpty();
        _h.Collab.Calls.Should().NotContain(c => c.StartsWith("remove-live-section", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deleting_UnwrapsTheSection_KeepingItsContent_AndRemovesItsJobsRunsAndInputs()
    {
        var doc = await _h.CreateDocumentAsync();
        var blocks = _h.Collab.BlockIds(doc);
        var source = _h.AddSource();
        var upstream = (await _h.CreateSectionAsync(doc, new { title = "Facts", placement = new { wrapBlocks = blocks.Take(1) } })).GetProperty("id").GetGuid();
        var reader = (await _h.CreateSectionAsync(doc, new
        {
            title = "Summary",
            inputs = new object[] { new { kind = "Section", sectionId = upstream }, new { kind = "Source", sourceId = source.Id } }
        })).GetProperty("id").GetGuid();
        _h.Runs.Runs.Add(new SectionRun(upstream, null, TriggerType.Manual, DateTime.UtcNow));
        await _h.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, upstream, TriggerType.Manual, DateTime.UtcNow));

        (await _h.As(_h.Member).DeleteAsync(_h.Url($"sections/{upstream}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Collab.Calls.Should().Contain($"remove-live-section {doc} {upstream}");
        _h.Collab.BlockIds(doc).Should().Contain(blocks[0], "the content stays, unwrapped");
        _h.Store.Sections.Select(s => s.Id).Should().Equal(reader);
        _h.Store.Sections.Single().Inputs.Should().ContainSingle(i => i.SourceId == source.Id, "the input on the deleted section goes");
        _h.Runs.Runs.Should().BeEmpty();
        _h.Jobs.Of(JobKind.RunSection, upstream).Should().BeEmpty();
    }

    /// <summary>
    /// At the limit, detaching a section, creating another and undoing the first, again and again, leaves sections
    /// paused past the limit. They can't run, by Update now either, until the limit leaves room for them.
    /// </summary>
    [Fact]
    public async Task SectionsBackPastTheLimit_CantBeUpdatedNowOrResumed_UntilThereIsRoom()
    {
        await using var limited = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 1));
        var doc = await limited.CreateDocumentAsync();
        var ids = new List<Guid> { (await limited.CreateSectionAsync(doc, new { title = "Section 0" })).GetProperty("id").GetGuid() };
        for (var i = 1; i <= 2; i++)
        {
            // Delete every section's node (detached: they no longer count), create one, then undo the deletions: the
            // sweep brings them back paused, since the workspace is at its limit again.
            var earlier = limited.Store.Sections.ToList();
            earlier.ForEach(s => s.Detach(DateTime.UtcNow));
            ids.Add((await limited.CreateSectionAsync(doc, new { title = $"Section {i}" })).GetProperty("id").GetGuid());
            earlier.ForEach(s => s.MarkPlaced(DateTime.UtcNow, paused: !s.Paused));
        }
        var member = limited.As(limited.Member);
        limited.Store.Sections.Count(s => s.Status == LiveSectionStatus.Paused).Should().Be(2, "two sections are back past the limit of 1");

        foreach (var pastTheLimit in ids.Take(2))
        {
            var run = await member.PostAsync(limited.Url($"sections/{pastTheLimit}/run"), null);
            run.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
            var problem = await run.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("type").GetString().Should().Be("limit-reached");
            problem.GetProperty("limit").GetString().Should().Be("live_sections");
            (await member.PutAsJsonAsync(limited.Url($"sections/{pastTheLimit}"), new { status = "Active" })).StatusCode
                .Should().Be(HttpStatusCode.PaymentRequired);
        }
        limited.Jobs.Jobs.Where(j => ids.Take(2).Contains(j.TargetId) && j.Trigger == TriggerType.Manual).Should().BeEmpty("nothing ran past the limit");
        (await member.PostAsync(limited.Url($"sections/{ids[2]}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Accepted, "the one within the limit runs");

        // Pausing the one within the limit too: none of them runs while the others fill the limit.
        (await member.PutAsJsonAsync(limited.Url($"sections/{ids[2]}"), new { status = "Paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await member.PostAsync(limited.Url($"sections/{ids[2]}/run"), null)).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);

        // Room again (the others are detached): the first one runs, and resumes.
        foreach (var other in limited.Store.Sections.Where(s => s.Id != ids[0]))
            other.Detach(DateTime.UtcNow);
        (await member.PostAsync(limited.Url($"sections/{ids[0]}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await member.PutAsJsonAsync(limited.Url($"sections/{ids[0]}"), new { status = "Active" })).StatusCode.Should().Be(HttpStatusCode.OK);
        limited.Store.Sections.Single(s => s.Id == ids[0]).PausedForLimit.Should().BeFalse();
    }

    /// <summary>
    /// Paused by a person before they were detached, sections come back paused whatever the limit says; Update now
    /// still keeps them within it.
    /// </summary>
    [Fact]
    public async Task SectionsPausedByHand_ThenBackPastTheLimit_CantBeUpdatedNow()
    {
        await using var limited = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 3));
        var doc = await limited.CreateDocumentAsync();
        var member = limited.As(limited.Member);
        var paused = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = (await limited.CreateSectionAsync(doc, new { title = $"Section {i}" })).GetProperty("id").GetGuid();
            (await member.PutAsJsonAsync(limited.Url($"sections/{id}"), new { status = "Paused" })).StatusCode.Should().Be(HttpStatusCode.OK);
            paused.Add(id);
        }
        var earlier = limited.Store.Sections.ToList();
        earlier.ForEach(s => s.Detach(DateTime.UtcNow));
        var active = (await limited.CreateSectionAsync(doc, new { title = "New" })).GetProperty("id").GetGuid();
        earlier.ForEach(s => s.MarkPlaced(DateTime.UtcNow)); // the undo, without the reason (as rows from before it was recorded)

        limited.Store.Sections.Count(s => s.Status != LiveSectionStatus.Detached).Should().Be(4, "one past the limit of 3");
        limited.Store.Sections.Should().OnlyContain(s => !s.PausedForLimit);
        foreach (var id in paused)
        {
            var run = await member.PostAsync(limited.Url($"sections/{id}/run"), null);
            run.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
            (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("limit").GetString().Should().Be("live_sections");
        }
        (await member.PostAsync(limited.Url($"sections/{active}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        // Within the limit, a paused section runs with Update now as before.
        limited.Store.Sections.Single(s => s.Id == active).Detach(DateTime.UtcNow);
        (await member.PostAsync(limited.Url($"sections/{paused[0]}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task UpdateNow_NeedsAiForTextItWrites_AndQueuesOneJob()
    {
        var doc = await _h.CreateDocumentAsync();
        var keep = (await _h.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var watch = (await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch" })).GetProperty("id").GetGuid();
        var items = (await _h.CreateSectionAsync(doc, new { title = "Shipped", mode = "AddItems" })).GetProperty("id").GetGuid();

        // AI is off: Keep current and Suggest an update (Watch) are refused; the built-in Add new items format isn't.
        (await _h.As(_h.Member).PostAsync(_h.Url($"sections/{keep}/run"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _h.As(_h.Member).PostAsync(_h.Url($"sections/{watch}/run"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var accepted = await _h.As(_h.Member).PostAsync(_h.Url($"sections/{items}/run"), null);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobId = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
        _h.Jobs.Jobs.Single().Id.Should().Be(jobId);

        await using var ai = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        var aiDoc = await ai.CreateDocumentAsync();
        var section = (await ai.CreateSectionAsync(aiDoc, new { title = "Pricing" })).GetProperty("id").GetGuid();

        var first = await ai.As(ai.Member).PostAsync(ai.Url($"sections/{section}/run"), null);
        var second = await ai.As(ai.Owner).PostAsync(ai.Url($"sections/{section}/run"), null);

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var id = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        secondBody.GetProperty("jobId").GetGuid().Should().Be(id, "one run is queued at a time");
        var job = ai.Jobs.Jobs.Should().ContainSingle().Subject;
        job.Kind.Should().Be(JobKind.RunSection);
        job.Trigger.Should().Be(TriggerType.Manual);
        job.RequestedByUserId.Should().Be(ai.Owner.Id, "the second request took the queued run over");
        secondBody.GetProperty("followUp").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task UpdateNow_AtTheWorkspacesDailyCap_IsLimitReached_WithoutAnUpgradeLink()
    {
        await using var ai = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi(new()
        {
            ["LiveSections:MaxModelCallsPerWorkspacePerDay"] = "1"
        }));
        var doc = await ai.CreateDocumentAsync();
        var keep = (await ai.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var items = (await ai.CreateSectionAsync(doc, new { title = "Shipped", mode = "AddItems" })).GetProperty("id").GetGuid();
        await ai.Factory.ModelCalls.AddAsync(ai.Acme.Id, ModelCaller.LiveSections, DateOnly.FromDateTime(DateTime.UtcNow), default);
        var queued = ai.Jobs.Jobs.Count;

        var refused = await ai.As(ai.Member).PostAsync(ai.Url($"sections/{keep}/run"), null);

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().Should().Be("limit-reached");
        problem.GetProperty("limit").GetString().Should().Be("model_calls_per_day");
        problem.GetProperty("max").GetInt32().Should().Be(1);
        problem.GetProperty("detail").GetString().Should().Contain("1 times today");
        problem.TryGetProperty("links", out _).Should().BeFalse("a server limit, which a plan doesn't change");
        ai.Jobs.Jobs.Should().HaveCount(queued, "nothing is queued");
        (await ai.As(ai.Member).PostAsync(ai.Url($"sections/{items}/run"), null)).StatusCode
            .Should().Be(HttpStatusCode.Accepted, "the built-in format needs no model");
    }

    [Fact]
    public async Task PausedSection_DoesNotPromiseAFollowUpWhileRunning()
    {
        var doc = await _h.CreateDocumentAsync();
        var id = (await _h.CreateSectionAsync(doc, new { title = "Feed", mode = "AddItems", instruction = "" })).GetProperty("id").GetGuid();
        var client = _h.As(_h.Member);
        (await client.PutAsJsonAsync(_h.Url($"sections/{id}"), new { status = "Paused" })).EnsureSuccessStatusCode();
        var queued = await _h.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, id, TriggerType.Manual, DateTime.UtcNow));
        queued.Claim("worker");
        (await client.PostAsync(_h.Url($"sections/{id}/run"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task UpdateNow_OnARunningRun_IsAFollowUp_AndTakingOverAQueuedRunNeedsUsageLeft()
    {
        await using var ai = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        var doc = await ai.CreateDocumentAsync();
        var section = (await ai.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var queued = await ai.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section, TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(2)));

        var takeOver = await ai.As(ai.Member).PostAsync(ai.Url($"sections/{section}/run"), null);

        (await takeOver.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid().Should().Be(queued.Id);
        ai.Factory.Usage.Reserved.Should().ContainSingle("a taken-over run is asked for like a new one");
        (queued.Trigger, queued.RequestedByUserId).Should().Be((TriggerType.Manual, ai.Member.Id));
        queued.ScheduledFor.Should().BeBefore(DateTime.UtcNow.AddSeconds(1));

        queued.Claim("worker");
        var followUp = await ai.As(ai.Owner).PostAsync(ai.Url($"sections/{section}/run"), null);

        followUp.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await followUp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("jobId").GetGuid().Should().Be(queued.Id);
        body.GetProperty("followUp").GetBoolean().Should().BeTrue();
        var stored = ai.Store.Sections.Single();
        (stored.InputsChangedBy, stored.InputsChangedByUserId).Should().Be((TriggerType.Manual, ai.Owner.Id));
        stored.DueAt.Should().BeOnOrBefore(DateTime.UtcNow, "it runs as soon as the running one is done");
        ai.Jobs.Jobs.Should().ContainSingle();
    }

    [Fact]
    public async Task UpdateNow_WithNoUsageLeft_LeavesTheQueuedRunToItsRequester()
    {
        await using var ai = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        var doc = await ai.CreateDocumentAsync();
        var section = (await ai.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var url = ai.Url($"sections/{section}/run");
        (await ai.As(ai.Member).PostAsync(url, null)).EnsureSuccessStatusCode();
        var queued = ai.Jobs.Jobs.Single();

        ai.Factory.Usage.Refuse = true;
        (await ai.As(ai.Owner).PostAsync(url, null)).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        queued.RequestedByUserId.Should().Be(ai.Member.Id);

        ai.Factory.Usage.Refuse = false;
        (await ai.As(ai.Owner).PostAsync(url, null)).EnsureSuccessStatusCode();
        ai.Jobs.Jobs.Should().ContainSingle();
        queued.RequestedByUserId.Should().Be(ai.Owner.Id);
        ai.Factory.Usage.Reserved.Select(r => r.AccountSub).Should().Equal(ai.Member.Sub, ai.Owner.Sub);
        ai.Factory.Usage.Released.Should().Equal("res_1", "res_2");
        ai.Factory.Usage.Committed.Should().BeEmpty("asking whether there is usage left is free");
    }

    [Fact]
    public async Task UpdateNow_WithoutTheAiFeature_Is402()
    {
        await using var noAi = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi());
        TestWorkspaces.SetPlan(noAi.Acme, TestWorkspaces.NoFeatures);
        var doc = await noAi.CreateDocumentAsync();
        var section = (await noAi.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();

        var refused = await noAi.As(noAi.Member).PostAsync(noAi.Url($"sections/{section}/run"), null);

        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("feature").GetString().Should().Be("ai");
        noAi.Jobs.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task Runs_AreListedNewestFirst()
    {
        var doc = await _h.CreateDocumentAsync();
        var id = (await _h.CreateSectionAsync(doc, new { title = "Pricing" })).GetProperty("id").GetGuid();
        var older = new SectionRun(id, Guid.NewGuid(), TriggerType.FirstFill, DateTime.UtcNow.AddMinutes(-5));
        older.RecordModel("test-model");
        older.AddTokens(1000, 200);
        older.Complete(SectionRunStatus.Succeeded, DateTime.UtcNow.AddMinutes(-4));
        var newer = new SectionRun(id, Guid.NewGuid(), TriggerType.SourceChange, DateTime.UtcNow);
        newer.Complete(SectionRunStatus.NoChange, DateTime.UtcNow);
        _h.Runs.Runs.AddRange([older, newer]);

        var runs = await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(_h.Url($"sections/{id}/runs"));

        runs.GetArrayLength().Should().Be(2);
        runs[0].GetProperty("status").GetString().Should().Be("NoChange");
        runs[1].GetProperty("trigger").GetString().Should().Be("FirstFill");
        runs[1].GetProperty("model").GetString().Should().Be("test-model");
        runs[1].GetProperty("tokens").GetInt64().Should().Be(1200);
        runs[1].GetProperty("suggestionId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task DocumentLists_CountWaitingChangesAndStaleSections_AndAPermanentDeleteTakesThemAlong()
    {
        var doc = await _h.CreateDocumentAsync();
        var watch = (await _h.CreateSectionAsync(doc, new { title = "Compare", mode = "Watch" })).GetProperty("id").GetGuid();
        var section = _h.Store.Sections.Single();
        section.MarkStale("Pricing page changed", "hash", DateTime.UtcNow);
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), _h.Acme.Id, doc, watch, Guid.NewGuid(), "Compare", "Update", [], DateTime.UtcNow);
        _h.Store.Suggestions.Add(suggestion);
        await _h.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, watch, TriggerType.Manual, DateTime.UtcNow));

        var list = await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(_h.Url("documents"));
        list[0].GetProperty("changesWaiting").GetInt32().Should().Be(1);
        list[0].GetProperty("staleSections").GetInt32().Should().Be(1);
        var one = await _h.As(_h.Viewer).GetFromJsonAsync<JsonElement>(_h.Url($"documents/{doc}"));
        one.GetProperty("changesWaiting").GetInt32().Should().Be(1);
        one.GetProperty("liveSectionCount").GetInt32().Should().Be(1);

        (await _h.As(_h.Member).DeleteAsync(_h.Url($"documents/{doc}"))).EnsureSuccessStatusCode();
        (await _h.As(_h.Member).DeleteAsync(_h.Url($"documents/{doc}?permanent=true"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        _h.Store.Sections.Should().BeEmpty();
        _h.Store.Suggestions.Should().BeEmpty();
        _h.Jobs.Jobs.Should().BeEmpty();
    }
}
