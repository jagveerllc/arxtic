using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The built-in templates (CONTRACTS C14): those in <c>templates/</c> are valid and embedded; <c>GET templates</c>
/// lists them; <c>POST documents</c> with a <c>templateKey</c> creates the document, its sources and its live
/// sections, and queues the first fills; a missing or bad slot is 400 and the limit is 402, leaving nothing behind.
/// </summary>
public sealed class TemplatesApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public void TheCatalog_HoldsTheTemplatesOfTheRepository_AndChecksThem()
    {
        var catalog = new TemplateCatalog();
        catalog.All.Select(t => t.Key).Should().Equal(
            "battlecard", "help-article", "inbox-digest", "investor-update", "policy-page", "project-status", "release-notes",
            "repository-guide", "research-digest", "runbook", "sprint-status-jira", "sprint-status-linear", "team-digest",
            "topic-tracker", "vendor-register", "web-page");
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "templates");
        Directory.GetFiles(root, "*.json").Select(Path.GetFileNameWithoutExtension).Order()
            .Should().Equal(catalog.All.Select(t => t.Key), "every file in templates/ is embedded");
        foreach (var template in catalog.All)
        {
            template.Sections.Should().NotBeEmpty();
            template.Slots.Should().NotBeEmpty($"{template.Key} reads at least one source");
            template.Markdown.Should().Contain("_Arxtic fills this in._");
        }

        var broken = """{"key":"x","name":"X","description":"","markdown":"<!-- live:a -->\nA\n<!-- /live -->","sections":[]}""";
        FluentActions.Invoking(() => TemplateCatalog.Parse("x", broken)).Should().Throw<InvalidOperationException>().WithMessage("*markers*");
        var loop = """
            {"key":"y","name":"Y","description":"","markdown":"<!-- live:a -->\nA\n<!-- /live -->","sections":[
              {"ref":"a","title":"A","mode":"Watch","changes":"AskFirst","rhythm":{"kind":"OnChange"},"inputs":[{"section":"a"}]}]}
            """;
        FluentActions.Invoking(() => TemplateCatalog.Parse("y", loop)).Should().Throw<InvalidOperationException>().WithMessage("*unknown section*");
    }

    [Fact]
    public void EverySample_BelongsToATemplate() => new TemplateCatalog().Samples.Select(s => s.Key).Should().Equal(
        "sample:battlecard", "sample:help-article", "sample:investor-update", "sample:runbook", "sample:vendor-register");

    [Fact]
    public async Task Members_ListTheTemplates_WithTheirSectionsAndInputs()
    {
        var response = await _h.As(_h.Viewer).GetAsync(_h.Url("templates"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await response.Content.ReadFromJsonAsync<JsonElement>();
        list.GetArrayLength().Should().Be(16, "a sample is found through its template");
        var card = list.EnumerateArray().Single(t => t.GetProperty("key").GetString() == "battlecard");
        (card.GetProperty("name").GetString(), card.GetProperty("sample").GetString()).Should().Be(("Sales battlecard", "sample:battlecard"));
        card.GetProperty("sections").EnumerateArray().Select(s => (s.GetProperty("ref").GetString(), s.GetProperty("mode").GetString()))
            .Should().Equal(("win", "Watch"), ("pricing", "KeepCurrent"), ("shipped", "AddItems"));
        var slot = card.GetProperty("inputs").EnumerateArray().First();
        card.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("optional").GetBoolean()).Should().Equal(false, true);
        (slot.GetProperty("slot").GetString(), slot.GetProperty("connector").GetString()).Should().Be(("pricingPage", "WebPage"));
        slot.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal("url");
        card.GetProperty("requires").EnumerateArray().Select(r => r.GetString()).Should().Equal("WebPage", "Rss");
        card.GetProperty("available").GetBoolean().Should().BeTrue("web pages and feeds need no setup");
        slot.GetProperty("sameAs").ValueKind.Should().Be(JsonValueKind.Null);
        list.EnumerateArray().Single(t => t.GetProperty("key").GetString() == "release-notes").GetProperty("inputs").EnumerateArray()
            .Select(i => i.GetProperty("sameAs").GetString()).Should().Equal(null, "commits");
        (await _h.As(_h.Outsider).GetAsync(_h.Url("templates"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ADocumentFromATemplate_GetsItsSourcesAndSections_AndTheirFirstFills()
    {
        var feed = new Source(_h.Roadmap.Id, ConnectorType.Rss, "Acme blog", """{"feedUrl":"https://example.com/feed"}""");
        _h.Sources.Sources.Add(feed);
        var seen = SourceSnapshot.Succeeded(feed.Id, DateTime.UtcNow.AddHours(-1), "feed", "hash", null, ["p1"], null, null);
        _h.Snapshots.Snapshots.Add(seen);

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id,
            title = "Acme",
            content = new
            {
                templateKey = "battlecard",
                timezone = "Europe/Berlin",
                inputs = new
                {
                    pricingPage = new { config = new { url = "https://acme.example.com/pricing" } },
                    changelogFeed = new { sourceId = feed.Id }
                }
            }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        var doc = view.GetProperty("id").GetGuid();
        var document = _h.Documents.Documents.Single(d => d.Id == doc);
        (document.TemplateKey, document.Title).Should().Be(("battlecard", "Acme"));
        document.Brief.Should().StartWith("A brief on one competitor");

        var sections = _h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        sections.Select(s => (s.Title, s.Mode)).Should().Equal(
            ("How we win", LiveSectionMode.Watch), ("Pricing", LiveSectionMode.KeepCurrent), ("What they shipped", LiveSectionMode.AddItems));
        sections.Should().OnlyContain(s => s.PlacedAt != null && s.CreatedByUserId == _h.Member.Id);
        foreach (var section in sections)
            _h.Collab.BlockIds(doc, section.Id).Should().NotBeEmpty($"the document holds {section.Title}'s node");
        var (win, pricing, shipped) = (sections[0], sections[1], sections[2]);
        shipped.Rhythm.Kind.Should().Be(RhythmKind.Weekly);
        sections.Should().OnlyContain(s => s.Rhythm.TimeZone == "Europe/Berlin", "the reader's time zone, Monday 09:00 there");
        win.UpstreamSectionIds().Should().Equal(pricing.Id, shipped.Id);

        var page = _h.Sources.Sources.Single(s => s.Id == pricing.SourceIds().Single());
        (page.ConnectorType, page.Name, page.ProjectId, page.CheckInterval).Should().Be((ConnectorType.WebPage, "Pricing page", _h.Roadmap.Id, CheckInterval.Every6Hours));
        page.ConnectionConfig.Should().Contain("https://acme.example.com/pricing");
        shipped.SourceIds().Should().Equal(feed.Id);
        shipped.Inputs.Single().LastSeenSnapshotId.Should().Be(seen.Id, "an existing source's input starts from its latest snapshot");

        _h.Jobs.Jobs.Where(j => j.Kind == JobKind.RunSection).Select(j => (j.TargetId, j.Trigger, j.RequestedByUserId))
            .Should().BeEquivalentTo([(pricing.Id, TriggerType.FirstFill, (Guid?)_h.Member.Id), (shipped.Id, TriggerType.FirstFill, (Guid?)_h.Member.Id),
                (win.Id, TriggerType.FirstFill, (Guid?)_h.Member.Id)],
                "every section with inputs gets its first fill, as one created on its own does: the Watch section records what it compares against");
    }

    [Fact]
    public async Task ASourceTheProjectAlreadyHas_IsUsed_NotMadeAgain()
    {
        var page = new Source(_h.Roadmap.Id, ConnectorType.WebPage, "Acme prices", """{"url":"https://acme.example.com/pricing"}""");
        _h.Sources.Sources.Add(page);
        var seen = SourceSnapshot.Succeeded(page.Id, DateTime.UtcNow.AddHours(-1), "Pro is $20", "hash", null, [], null, null);
        _h.Snapshots.Snapshots.Add(seen);

        var response = await _h.As(_h.Member).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id,
            title = "Acme",
            content = new
            {
                templateKey = "battlecard",
                inputs = new
                {
                    pricingPage = new { config = new { url = "https://acme.example.com/pricing" } },
                    changelogFeed = new { config = new { feedUrl = "https://acme.example.com/feed" } }
                }
            }
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var doc = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var input = Assert.Single(_h.Store.Sections.Single(s => s.DocumentId == doc && s.Title == "Pricing").Inputs);
        Assert.Equal(page.Id, input.SourceId);
        Assert.Equal(seen.Id, input.LastSeenSnapshotId);
        Assert.Equal([ConnectorType.WebPage, ConnectorType.Rss], _h.Sources.Sources.Select(s => s.ConnectorType));
    }

    /// <summary>The web app's first question: a feed fills the web page brief's slot as well as a page does.</summary>
    [Fact]
    public async Task TheWebPageBrief_TakesAFeedInstead()
    {
        var feed = await CreateAsync("web-page", new { page = new { connector = "Rss", config = new { feedUrl = "https://acme.example.com/feed" } } });
        feed.StatusCode.Should().Be(HttpStatusCode.Created, await feed.Content.ReadAsStringAsync());

        _h.Sources.Sources.Select(s => (s.ConnectorType, s.Name)).Should().Equal((ConnectorType.Rss, "Web page"));
    }

    /// <summary>One tap: the request names nothing but the key, and the sample brings its sources as notes.</summary>
    [Theory]
    [InlineData("sample:battlecard", "$29")]
    [InlineData("sample:help-article", "100,000")]
    [InlineData("sample:investor-update", "$91,300")]
    [InlineData("sample:runbook", "ops deploy --env production")]
    [InlineData("sample:vendor-register", "Lumen Insights")]
    public async Task ASample_BringsItsText_AndItsSourcesAsNotes_OneFactAhead(string key, string ahead)
    {
        var sample = new TemplateCatalog().Find(key)!;

        var response = await _h.As(_h.Member).PostAsJsonAsync(
            _h.Url("documents"), new { projectId = _h.Roadmap.Id, title = sample.Name, content = new { templateKey = key } });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var doc = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        sample.Markdown.Should().StartWith("This is a sample").And.NotContain("_Arxtic fills this in._");
        _h.Sources.Sources.Select(s => (s.ConnectorType, s.Name)).Should().Equal(sample.Slots.Select(s => (ConnectorType.Manual, s.Name!)));
        foreach (var (slot, source) in sample.Slots.Zip(_h.Sources.Sources))
            source.ConnectionConfig.Should().Be(slot.Config!.Value.GetString());
        var sections = _h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        sections.Select(s => s.Title).Should().Equal(sample.Sections.Select(s => s.Title));
        sections.Should().OnlyContain(s => s.Changes == ChangesMode.AskFirst);
        sample.Slots.Should().Contain(s => s.Config!.Value.GetString()!.Contains(ahead), "a source has moved on");
        sample.Markdown.Should().NotContain(ahead, "so a change is suggested");
    }

    [Fact]
    public async Task AnOptionalSlotLeftOut_LeavesOutWhatReadsOnlyIt()
    {
        var response = await CreateAsync("battlecard", new { pricingPage = new { config = new { url = "https://acme.example.com/pricing" } } });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var doc = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var sections = _h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        sections.Select(s => s.Title).Should().Equal("How we win", "Pricing");
        sections[0].UpstreamSectionIds().Should().Equal(sections[1].Id);
        _h.Sources.Sources.Should().ContainSingle();
    }

    [Fact]
    public void WithoutASlot_ItsSectionsGo_WithWhatReadsOnlyThem_AndTheirText()
    {
        var register = new TemplateCatalog().Find("vendor-register")!;

        var terms = register.Without(["subprocessorsPage", "privacyPage"]);

        terms.Sections.Select(s => s.Ref).Should().Equal("decision", "terms", "record");
        terms.Sections[0].Inputs.Select(i => i.Section).Should().Equal("terms");
        terms.Sections[2].Inputs.Select(i => i.Slot).Should().Equal("termsPage");
        TemplateCatalog.Marker().Matches(terms.Markdown).Select(m => m.Groups[1].Value).Should().Equal("decision", "terms", "record");
        terms.Markdown.Should().NotContain("## Personal data").And.Contain("## Record of changes");
        register.Without([]).Should().BeEquivalentTo(register);
        register.Without(["termsPage", "subprocessorsPage", "privacyPage"]).Sections.Should().BeEmpty("the decision reads only what is gone");
    }

    [Fact]
    public async Task ATemplatesWatchSection_ThatReadsOnlyASection_GoesStaleOnTheFirstUpstreamChange()
    {
        var ai = new ScriptedAiClient();
        var checker = new ScriptedSourceChecker();
        await using var h = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi(), services =>
        {
            services.AddSingleton<IAiClient>(ai);
            services.AddSingleton<Arxtic.Application.Sources.ISourceChecker>(checker);
        });
        var page = new Source(h.Roadmap.Id, ConnectorType.Manual, "Pricing note", """{"content":"Starter costs $15 per month."}""");
        var notes = new Source(h.Roadmap.Id, ConnectorType.Manual, "Changelog note", """{"content":"Nothing shipped yet."}""");
        h.Sources.Sources.AddRange([page, notes]);
        h.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(page.Id, DateTime.UtcNow.AddMinutes(-5), "Starter costs $15 per month.", "h1", null, null, null, null));
        h.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(notes.Id, DateTime.UtcNow.AddMinutes(-5), "Nothing shipped yet.", "h2", null, null, null, null));

        var created = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Acme",
            content = new { templateKey = "battlecard", inputs = new { pricingPage = new { sourceId = page.Id }, changelogFeed = new { sourceId = notes.Id } } }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var sections = h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        var (pricing, compare) = (sections.Single(s => s.Title == "Pricing"), sections.Single(s => s.Title == "How we win"));
        h.Jobs.Of(JobKind.RunSection, compare.Id).Should().ContainSingle(j => j.Trigger == TriggerType.FirstFill, "it reads only other sections");
        var placeholder = h.Collab.BlockIds(doc, pricing.Id)[1];
        ai.Then(_ => new
        {
            changed = true, summary = "Filled in the plans.",
            edits = new[] { new { op = "replace", block = placeholder, markdown = "| Plan | Monthly price |\n|---|---|\n| Starter | $15 |",
                citations = new[] { new { source = "s1", quote = "Starter costs $15 per month" } } } }
        });

        await WorkAsync(h);

        compare.LastInputsHash.Should().NotBeNull("its first fill recorded what it compares against");
        compare.State.Should().Be(LiveSectionState.UpToDate);
        var suggestion = h.Store.Suggestions.Single(s => s.SectionId == pricing.Id && s.IsPending);
        (await h.As(h.Member).PostAsync(h.Url($"suggestions/{suggestion.Id}/accept"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
        compare.InputsChangedBy.Should().Be(TriggerType.UpstreamChange);
        await h.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, compare.Id, TriggerType.UpstreamChange, DateTime.UtcNow.AddSeconds(-1)));

        await WorkAsync(h);

        compare.State.Should().Be(LiveSectionState.Stale, "the first change of what it reads");
        compare.StaleReason.Should().Contain("Pricing");
    }

    [Fact]
    public async Task OnAPlanWithoutAi_ATemplatesFirstFillIsSkipped_NotFailing_AndRunsOnceThePlanHasAi()
    {
        var ai = new ScriptedAiClient();
        await using var h = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi(new() { ["LiveSections:DebounceSeconds"] = "0" }), services =>
        {
            services.AddSingleton<IAiClient>(ai);
            services.AddSingleton<Arxtic.Application.Sources.ISourceChecker>(new ScriptedSourceChecker());
        });
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.NoFeatures);
        var page = new Source(h.Roadmap.Id, ConnectorType.Manual, "Pricing note", """{"content":"Starter costs $15 per month."}""");
        var notes = new Source(h.Roadmap.Id, ConnectorType.Manual, "Changelog note", """{"content":"Nothing shipped yet."}""");
        h.Sources.Sources.AddRange([page, notes]);
        h.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(page.Id, DateTime.UtcNow.AddMinutes(-5), "Starter costs $15 per month.", "h1", null, null, null, null));
        h.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(notes.Id, DateTime.UtcNow.AddMinutes(-5), "Nothing shipped yet.", "h2", null, null, null, null));

        var created = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Acme",
            content = new { templateKey = "battlecard", inputs = new { pricingPage = new { sourceId = page.Id }, changelogFeed = new { sourceId = notes.Id } } }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pricing = h.Store.Sections.Single(s => s.DocumentId == doc && s.Title == "Pricing");

        await WorkAsync(h);

        var run = h.Runs.Runs.Single(r => r.SectionId == pricing.Id);
        (run.Status, run.Error).Should().Be((SectionRunStatus.Skipped, "AI generation isn't included in this workspace's plan."));
        pricing.State.Should().NotBe(LiveSectionState.Failing);
        pricing.LastError.Should().BeNull();
        h.Notifications.Notifications.Should().NotContain(n => n.Kind == NotificationKind.SectionFailing);
        ai.Requests.Should().BeEmpty();
        pricing.InputsChangedAt.Should().NotBeNull("its first fill waits for AI");

        // While the plan lacks ai the sweep leaves it out; once the plan has ai, the sweep runs it.
        await SweepAsync(h);
        h.Jobs.Of(JobKind.RunSection, pricing.Id).Should().NotContain(j => j.Status == UpdateJobStatus.Queued);
        TestWorkspaces.SetPlan(h.Acme, TestWorkspaces.Everything);
        var placeholder = h.Collab.BlockIds(doc, pricing.Id)[1];
        ai.Then(_ => new
        {
            changed = true, summary = "Filled in the plans.",
            edits = new[] { new { op = "replace", block = placeholder, markdown = "| Plan | Monthly price |\n|---|---|\n| Starter | $15 |",
                citations = new[] { new { source = "s1", quote = "Starter costs $15 per month" } } } }
        });
        await SweepAsync(h);
        await WorkAsync(h);

        ai.SectionCalls.Should().Be(1);
        h.Store.Suggestions.Should().ContainSingle(s => s.SectionId == pricing.Id && s.IsPending);
    }

    private static async Task SweepAsync(LiveSectionsApiHarness h)
    {
        await using var scope = h.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetServices<Arxtic.Application.Worker.IScheduledSweep>()
            .OfType<Arxtic.Application.Pipeline.Sweeps.SectionRhythmSweep>().Single().SweepAsync(default);
    }

    /// <summary>Runs every job that is due, as the worker would.</summary>
    private static async Task WorkAsync(LiveSectionsApiHarness h)
    {
        foreach (var job in h.Jobs.Jobs.Where(j => j.Status == UpdateJobStatus.Queued))
            TestJobs.MakeDue(job);
        var processor = new Arxtic.Application.Worker.JobProcessorService(
            h.Factory.Services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new Arxtic.Application.Worker.WorkerOptions()),
            h.Factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Arxtic.Application.Worker.JobProcessorService>>());
        for (var i = 0; i < 10 && await processor.ProcessCycleAsync(default); i++)
        {
        }
    }

    [Fact]
    public async Task AMissingOrBadSlot_Is400_AndLeavesNothingBehind()
    {
        var other = new Source(_h.Elsewhere.Id, ConnectorType.Rss, "Theirs", """{"feedUrl":"https://example.com/feed"}""");
        _h.Sources.Sources.Add(other);
        var sources = _h.Sources.Sources.Count;

        var missing = await CreateAsync("battlecard", new { changelogFeed = new { config = new { feedUrl = "https://acme.example.com/feed" } } });
        var unknown = await CreateAsync("no-such-template", new { });
        var badZone = await _h.As(_h.Member).PostAsJsonAsync(_h.Url("documents"), new
        {
            projectId = _h.Roadmap.Id, title = "Acme",
            content = new { templateKey = "topic-tracker", timezone = "Mars/Olympus", inputs = new { } }
        });
        // The first slot makes a new source; the second names another workspace's: the new one is removed again.
        var elsewhere = await CreateAsync("battlecard", new
        {
            pricingPage = new { config = new { url = "https://acme.example.com/pricing" } },
            changelogFeed = new { sourceId = other.Id }
        });

        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadAsStringAsync()).Should().Contain("The template needs Pricing page.");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badZone.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badZone.Content.ReadAsStringAsync()).Should().Contain("IANA");
        elsewhere.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _h.Documents.Documents.Should().BeEmpty();
        _h.Store.Sections.Should().BeEmpty();
        _h.Sources.Sources.Should().HaveCount(sources);
        _h.Jobs.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task PastTheLimit_ATemplateIs402_AndNothingIsCreated()
    {
        await using var limited = new LiveSectionsApiHarness();
        TestWorkspaces.SetPlan(limited.Acme, TestWorkspaces.Limited("live_sections", 2));

        var response = await limited.As(limited.Member).PostAsJsonAsync(limited.Url("documents"), new
        {
            projectId = limited.Roadmap.Id,
            title = "Acme",
            content = new
            {
                templateKey = "battlecard",
                inputs = new
                {
                    pricingPage = new { config = new { url = "https://acme.example.com/pricing" } },
                    changelogFeed = new { config = new { feedUrl = "https://acme.example.com/feed" } }
                }
            }
        });

        response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        (problem.GetProperty("type").GetString(), problem.GetProperty("limit").GetString()).Should().Be(("limit-reached", "live_sections"));
        limited.Documents.Documents.Should().BeEmpty();
        limited.Sources.Sources.Should().BeEmpty();
        limited.Store.Sections.Should().BeEmpty();
    }

    private Task<HttpResponseMessage> CreateAsync(string templateKey, object inputs) =>
        _h.As(_h.Member).PostAsJsonAsync(_h.Url("documents"), new { projectId = _h.Roadmap.Id, title = "Acme", content = new { templateKey, inputs } });
}
