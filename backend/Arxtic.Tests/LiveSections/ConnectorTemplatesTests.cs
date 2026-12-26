using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.LiveSections.Templates;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Application.Sources.InboundEmail;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The templates that read a team's own tools and those for one use each (CONTRACTS C44). Each lists the connectors it <c>requires</c> and is <c>available</c> only when the server has all
/// of them set up; each is created with new sources through the real connectors' settings checks, and runs its first
/// fills against fake sources. A new source whose connector isn't set up, or whose project lacks the account it reads
/// through, is 400 and leaves nothing behind.
/// </summary>
public sealed class ConnectorTemplatesTests
{
    public static readonly TheoryData<string> NewTemplates =
    [
        "release-notes", "policy-page", "team-digest", "sprint-status-jira", "sprint-status-linear", "inbox-digest",
        "battlecard", "help-article", "vendor-register", "investor-update", "runbook"
    ];

    /// <summary>What the gallery's create form sends for each slot of each new template: exactly its fields.</summary>
    private static readonly Dictionary<string, Dictionary<string, object>> Filled = new()
    {
        ["release-notes"] = new()
        {
            ["commits"] = new { owner = "acme", repo = "app" },
            ["releases"] = new { owner = "acme", repo = "app" }
        },
        ["policy-page"] = new() { ["policyDocument"] = new { file = "1AbCdEfGhIjKlMnOpQrStUv", name = "Travel policy" } },
        ["team-digest"] = new() { ["channel"] = new { channel = "C0123ABCD" } },
        ["sprint-status-jira"] = new()
        {
            ["openIssues"] = new { jql = "project = ENG AND sprint in openSprints() AND statusCategory != Done" },
            ["doneIssues"] = new { jql = "project = ENG AND statusCategory = Done AND resolved >= -14d" }
        },
        ["sprint-status-linear"] = new() { ["openIssues"] = new { team = "ENG" }, ["doneIssues"] = new { team = "ENG" } },
        ["inbox-digest"] = new() { ["inbox"] = new { } },
        ["battlecard"] = new()
        {
            ["pricingPage"] = new { url = "https://acme.example.com/pricing" },
            ["changelogFeed"] = new { feedUrl = "https://acme.example.com/feed" }
        },
        ["help-article"] = new()
        {
            ["productPage"] = new { url = "https://harbor.example.com/export" },
            ["releaseNotes"] = new { url = "https://harbor.example.com/changelog" }
        },
        ["vendor-register"] = new()
        {
            ["termsPage"] = new { url = "https://acme.example.com/terms" },
            ["subprocessorsPage"] = new { url = "https://acme.example.com/subprocessors" },
            ["privacyPage"] = new { url = "https://acme.example.com/privacy" }
        },
        ["investor-update"] = new() { ["figures"] = new { url = "https://docs.google.com/spreadsheets/d/1AbCdEfGhIjKlMnOpQrStUv/edit" } },
        ["runbook"] = new()
        {
            ["guide"] = new { owner = "acme", repo = "app", path = "docs/deploy.md" },
            ["codeowners"] = new { owner = "acme", repo = "app" }
        }
    };

    /// <summary>Every connector set up: credentials can be stored, Google has its client, inbound email is on.</summary>
    private static Dictionary<string, string?> AllSetUp(Dictionary<string, string?>? more = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["App:SigningSecret"] = TestCredentials.Secret,
            ["Sources:Google:ClientId"] = "test-google-client",
            ["Sources:Google:ClientSecret"] = "test-google-secret",
            ["Sources:InboundEmail:AddressTemplate"] = "arxtic+{token}@example.org",
            ["Sources:InboundEmail:Format"] = "mime",
            ["Sources:InboundEmail:Secret"] = "inbound-secret-0123456789"
        };
        foreach (var (key, value) in more ?? [])
            settings[key] = value;
        return settings;
    }

    private sealed class Setup
    {
        public FakeOutsideAccounts Accounts { get; } = new();
        public InMemoryInboundEmailStore Inbound { get; } = new();

        public LiveSectionsApiHarness Harness(
            Dictionary<string, string?>? settings = null) => new(settings, services =>
        {
            services.AddFakeAccounts(Accounts);
            services.AddSingleton<IInboundEmailStore>(Inbound);
            services.AddSingleton<Arxtic.Application.Sources.ISourceChecker>(new ScriptedSourceChecker());
        });

        /// <summary>The project's account for each provider that needs one, working unless said otherwise.</summary>
        public void Connect(Guid projectId, bool refused = false, params ConnectorType[] providers)
        {
            foreach (var provider in providers.Length > 0 ? providers : [ConnectorType.Slack, ConnectorType.Jira, ConnectorType.Linear])
                Accounts.Add(projectId, provider, refusedAt: refused ? DateTimeOffset.UtcNow : null);
        }
    }

    [Fact]
    public void EachNewTemplate_Parses_WithItsSectionsAndSlots()
    {
        var catalog = new TemplateCatalog();

        Describe(catalog.Find("release-notes")!).Should().Equal(
            "unreleased KeepCurrent OnChange <- commits:GitHub, releases:GitHub",
            "released AddItems OnChange <- releases:GitHub");
        Describe(catalog.Find("policy-page")!).Should().Equal(
            "summary KeepCurrent Weekly <- policyDocument:GoogleDrive",
            "policy Watch OnChange <- policyDocument:GoogleDrive");
        Describe(catalog.Find("team-digest")!).Should().Equal(
            "week AddItems Weekly <- channel:Slack",
            "decisions KeepCurrent Daily <- channel:Slack",
            "questions Watch OnChange <- §decisions");
        Describe(catalog.Find("sprint-status-jira")!).Should().Equal(
            "open KeepCurrent OnChange <- openIssues:Jira",
            "done AddItems Weekly <- doneIssues:Jira",
            "risks Watch OnChange <- §open, §done");
        Describe(catalog.Find("sprint-status-linear")!).Should().Equal(
            "open KeepCurrent OnChange <- openIssues:Linear",
            "done AddItems Weekly <- doneIssues:Linear",
            "risks Watch OnChange <- §open, §done");
        Describe(catalog.Find("inbox-digest")!).Should().Equal(
            "latest AddItems OnChange <- inbox:InboundEmail",
            "summary KeepCurrent Daily <- §latest");
        Describe(catalog.Find("battlecard")!).Should().Equal(
            "win Watch OnChange <- §pricing, §shipped",
            "pricing KeepCurrent OnChange <- pricingPage:WebPage",
            "shipped AddItems Weekly <- changelogFeed:Rss");
        Describe(catalog.Find("help-article")!).Should().Equal(
            "steps KeepCurrent OnChange <- productPage:WebPage, releaseNotes:WebPage",
            "limits KeepCurrent OnChange <- productPage:WebPage, releaseNotes:WebPage",
            "trouble Watch OnChange <- §steps, §limits");
        Describe(catalog.Find("vendor-register")!).Should().Equal(
            "decision Watch OnChange <- §terms, §subprocessors, §privacy",
            "terms KeepCurrent OnChange <- termsPage:WebPage",
            "subprocessors KeepCurrent OnChange <- subprocessorsPage:WebPage",
            "privacy KeepCurrent OnChange <- privacyPage:WebPage",
            "record KeepCurrent OnChange <- termsPage:WebPage, subprocessorsPage:WebPage, privacyPage:WebPage");
        Describe(catalog.Find("investor-update")!).Should().Equal(
            "highlights Watch OnChange <- §figures",
            "figures KeepCurrent OnChange <- figures:WebPage",
            "reading KeepCurrent OnChange <- §figures");
        Describe(catalog.Find("runbook")!).Should().Equal(
            "trouble Watch OnChange <- §commands, §owners",
            "commands KeepCurrent OnChange <- guide:GitHub",
            "owners KeepCurrent OnChange <- codeowners:GitHub");

        catalog.Find("release-notes")!.Slots.Select(s => s.Config?.GetProperty("mode").GetString()).Should().Equal("commits", "releases");
        catalog.Find("sprint-status-linear")!.Slots.Select(s => s.Config?.GetProperty("states").GetArrayLength()).Should().Equal(3, 1);
        foreach (var key in Filled.Keys)
        {
            var template = catalog.Find(key)!;
            template.Slots.Should().OnlyContain(
                s => s.Connector == ConnectorType.WebPage || s.Connector == ConnectorType.Rss || !string.IsNullOrWhiteSpace(s.Hint), $"{key}'s form says what each slot wants");
            template.Sections.Should().OnlyContain(s => s.Changes == ChangesMode.AskFirst);
            template.Sections.Where(s => s.Mode == LiveSectionMode.AddItems).All(s => s.Instruction == "")
                .Should().BeTrue("Add new items uses the built-in format, so it works without AI");
            template.Sections.Where(s => s.Mode == LiveSectionMode.KeepCurrent).Should().OnlyContain(s => !string.IsNullOrWhiteSpace(s.Instruction));
        }

        // A slot that two sections read is one source, described the same way in both.
        var twoWays = """
            {"key":"z","name":"Z","description":"","markdown":"<!-- live:a -->\nA\n<!-- /live -->\n<!-- live:b -->\nB\n<!-- /live -->","sections":[
              {"ref":"a","title":"A","mode":"Watch","changes":"AskFirst","rhythm":{"kind":"OnChange"},"inputs":[{"slot":"s","label":"S","connector":"Rss","fields":["feedUrl"]}]},
              {"ref":"b","title":"B","mode":"Watch","changes":"AskFirst","rhythm":{"kind":"OnChange"},"inputs":[{"slot":"s","label":"S","connector":"Rss","fields":["url"]}]}]}
            """;
        FluentActions.Invoking(() => TemplateCatalog.Parse("z", twoWays)).Should().Throw<InvalidOperationException>().WithMessage("*described two ways*");

        // Release notes reads its releases from the commits' repository unless the form is told otherwise.
        catalog.Find("release-notes")!.Slots.Select(s => s.SameAs).Should().Equal(null, "commits");
        string SameAs(string sameAs, string fields) => $$"""
            {"key":"w","name":"W","description":"","markdown":"<!-- live:a -->\nA\n<!-- /live -->","sections":[
              {"ref":"a","title":"A","mode":"Watch","changes":"AskFirst","rhythm":{"kind":"OnChange"},"inputs":[
                {"slot":"one","label":"One","connector":"GitHub","fields":["owner","repo"]},
                {"slot":"two","label":"Two","connector":"GitHub","fields":{{fields}},"sameAs":"{{sameAs}}"}]}]}
            """;
        TemplateCatalog.Parse("w", SameAs("one", "[\"owner\",\"repo\"]")).Slots[1].SameAs.Should().Be("one");
        FluentActions.Invoking(() => TemplateCatalog.Parse("w", SameAs("two", "[\"owner\",\"repo\"]"))).Should().Throw<InvalidOperationException>()
            .WithMessage("*isn't an earlier slot*");
        TemplateCatalog.Parse("w", SameAs("one", "[\"owner\"]")).Slots[1].SameAs.Should().Be("one", "it takes only what it asks for");
        FluentActions.Invoking(() => TemplateCatalog.Parse("w", SameAs("one", "[\"owner\",\"path\"]"))).Should().Throw<InvalidOperationException>()
            .WithMessage("*lacks one of its fields*");
    }

    private static IEnumerable<string> Describe(DocumentTemplate template) => template.Sections.Select(s =>
        $"{s.Ref} {s.Mode} {s.Rhythm.Kind} <- " + string.Join(", ", s.Inputs.Select(i => i.Section is { } other ? $"§{other}" : $"{i.Slot}:{i.Connector}")));

    [Fact]
    public async Task EverySlot_AsksOnlyForSettingsItsConnectorHas_AsTextTheFormCanTake()
    {
        await using var h = new Setup().Harness(AllSetUp());
        var connectors = h.Factory.Services.GetRequiredService<IConnectorFactory>();

        foreach (var template in new TemplateCatalog().All)
        {
            foreach (var slot in template.Slots)
            {
                var fields = connectors.GetConnector(slot.Connector!.Value).Describe().Fields.ToDictionary(f => f.Key);
                foreach (var key in slot.Fields ?? [])
                {
                    fields.Should().ContainKey(key, $"{template.Key}'s slot {slot.Slot} asks for it");
                    fields[key].Kind.Should().BeOneOf([ConfigFieldKind.Text, ConfigFieldKind.Url, ConfigFieldKind.Textarea],
                        "the create form sends each field as text");
                }
                if (slot.Config is { ValueKind: JsonValueKind.Object } defaults)
                    defaults.EnumerateObject().Select(p => p.Name).Should().OnlyContain(k => fields.ContainsKey(k), $"{template.Key}'s slot {slot.Slot} defaults it");
            }
        }
    }

    [Fact]
    public async Task TheGallery_ListsWhatEachTemplateRequires_AndMarksItUnavailable_UntilTheServerHasItsConnectors()
    {
        await using (var bare = new Setup().Harness())
        {
            var list = await ListAsync(bare);
            list.Should().HaveCount(16);
            list.ToDictionary(t => t.Key, t => (t.Requires, t.Available)).Should().BeEquivalentTo(new Dictionary<string, (string[], bool)>
            {
                ["battlecard"] = (["WebPage", "Rss"], true),
                ["help-article"] = (["WebPage"], true),
                ["vendor-register"] = (["WebPage"], true),
                ["investor-update"] = (["WebPage"], true),
                ["runbook"] = (["GitHub"], true),
                ["project-status"] = (["GitHub"], true),
                ["web-page"] = (["WebPage"], true),
                ["research-digest"] = (["Rss"], true),
                ["topic-tracker"] = (["Rss", "WebPage"], true),
                ["release-notes"] = (["GitHub"], true),
                ["repository-guide"] = (["GitHub"], true),
                // Sign-in requires App:SigningSecret, so credentials can be stored: Slack, Jira and Linear are set up.
                // No Google client, inbound email off.
                ["policy-page"] = (["GoogleDrive"], false),
                ["team-digest"] = (["Slack"], true),
                ["sprint-status-jira"] = (["Jira"], true),
                ["sprint-status-linear"] = (["Linear"], true),
                ["inbox-digest"] = (["InboundEmail"], false)
            }, o => o.WithStrictOrdering());
            var jira = list.Single(t => t.Key == "sprint-status-jira");
            jira.Inputs.Select(i => (i.Slot, i.Connector, string.Join(",", i.Fields))).Should().Equal(("openIssues", "Jira", "jql"), ("doneIssues", "Jira", "jql"));
            jira.Inputs.Should().OnlyContain(i => i.Hint != null && i.Hint.Contains("JQL"));
            list.Single(t => t.Key == "battlecard").Inputs.Should().OnlyContain(i => i.Hint == null);
        }

        await using (var all = new Setup().Harness(AllSetUp()))
            (await ListAsync(all)).Should().OnlyContain(t => t.Available);
    }

    private sealed record Summary(string Key, string[] Requires, bool Available, SlotView[] Inputs);

    private sealed record SlotView(string Slot, string Connector, string[] Fields, string? Hint);

    private static async Task<List<Summary>> ListAsync(LiveSectionsApiHarness h)
    {
        var response = await h.As(h.Viewer).GetAsync(h.Url("templates"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.EnumerateArray().Select(t => new Summary(
            t.GetProperty("key").GetString()!,
            t.GetProperty("requires").EnumerateArray().Select(r => r.GetString()!).ToArray(),
            t.GetProperty("available").GetBoolean(),
            t.GetProperty("inputs").EnumerateArray().Select(i => new SlotView(
                i.GetProperty("slot").GetString()!, i.GetProperty("connector").GetString()!,
                i.GetProperty("fields").EnumerateArray().Select(f => f.GetString()!).ToArray(),
                i.GetProperty("hint").ValueKind == JsonValueKind.Null ? null : i.GetProperty("hint").GetString())).ToArray())).ToList();
    }

    [Theory]
    [MemberData(nameof(NewTemplates))]
    public async Task EachNewTemplate_CreatesItsSourcesThroughTheirConnectors_AndItsSections_AndQueuesTheirFirstFills(string key)
    {
        var setup = new Setup();
        await using var h = setup.Harness(AllSetUp());
        setup.Connect(h.Roadmap.Id);
        var template = new TemplateCatalog().Find(key)!;

        var response = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = template.Name, content = new { templateKey = key, timezone = "Europe/Berlin", inputs = Inputs(key) }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var doc = body.GetProperty("id").GetGuid();
        h.Documents.Documents.Single(d => d.Id == doc).TemplateKey.Should().Be(key);
        h.Documents.Documents.Single(d => d.Id == doc).Brief.Should().Be(template.Brief);

        // One new source per slot, through the sources command: the connector's settings check, the template's
        // defaults under what the form sent, its name and interval.
        h.Sources.Sources.Should().HaveCount(template.Slots.Count);
        foreach (var slot in template.Slots)
        {
            var source = h.Sources.Sources.Single(s => s.Name == slot.Name);
            (source.ConnectorType, source.ProjectId, source.CheckInterval).Should().Be((slot.Connector!.Value, h.Roadmap.Id, slot.CheckInterval!.Value));
            var config = JsonDocument.Parse(source.ConnectionConfig ?? "{}").RootElement;
            foreach (var field in slot.Fields ?? [])
                config.TryGetProperty(field, out _).Should().BeTrue($"{slot.Slot} keeps its {field}");
            foreach (var setting in slot.Config?.EnumerateObject() ?? default(JsonElement.ObjectEnumerator))
                JsonSerializer.Serialize(config.GetProperty(setting.Name)).Should().Be(JsonSerializer.Serialize(setting.Value), $"{slot.Slot}'s default {setting.Name}");
        }
        if (key == "inbox-digest")
            setup.Inbound.Addresses.Should().ContainKey(h.Sources.Sources.Single().Id, "a template's inbound source gets its address too");
        var createdSources = body.GetProperty("createdSources").EnumerateArray().ToList();
        createdSources.Select(c => (c.GetProperty("slot").GetString(), c.GetProperty("sourceId").GetGuid(), c.GetProperty("name").GetString()))
            .Should().BeEquivalentTo(template.Slots.Select(slot => (slot.Slot, h.Sources.Sources.Single(x => x.Name == slot.Name).Id, slot.Name)));
        createdSources.Select(c => c.GetProperty("inboundAddress").ValueKind == JsonValueKind.String).Should()
            .AllBeEquivalentTo(key == "inbox-digest", "only an inbound email source has an address, so the person can forward mail at once");

        var sections = h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        sections.Select(s => (s.Title, s.Mode, s.Rhythm.Kind)).Should().Equal(template.Sections.Select(s => (s.Title, s.Mode, s.Rhythm.Kind)));
        sections.Should().OnlyContain(s => s.Rhythm.TimeZone == "Europe/Berlin" && s.Changes == ChangesMode.AskFirst);
        foreach (var (section, spec) in sections.Zip(template.Sections))
        {
            h.Collab.BlockIds(doc, section.Id).Should().NotBeEmpty($"the document holds {section.Title}'s node");
            section.SourceIds().Select(id => h.Sources.Sources.Single(s => s.Id == id).Name)
                .Should().Equal(spec.Inputs.Where(i => i.Slot is not null).Select(i => i.Name));
            section.UpstreamSectionIds().Select(id => sections.Single(s => s.Id == id).Title)
                .Should().Equal(spec.Inputs.Where(i => i.Section is not null).Select(i => template.Sections.Single(t => t.Ref == i.Section).Title));
        }
        h.Jobs.Jobs.Where(j => j.Kind == JobKind.RunSection).Select(j => (j.TargetId, j.Trigger))
            .Should().BeEquivalentTo(sections.Select(s => (s.Id, TriggerType.FirstFill)));
    }

    [Fact]
    public async Task ATemplateUsedAgainInAProject_NamesItsNewSourcesAfterTheDocument_AndMakesNoneItHas()
    {
        var setup = new Setup();
        await using var h = setup.Harness(AllSetUp());
        setup.Connect(h.Roadmap.Id);

        async Task<List<string>> CreateAsync(string title, string repo)
        {
            var from = new { config = new { owner = "acme", repo } };
            var response = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
            {
                projectId = h.Roadmap.Id, title, content = new { templateKey = "release-notes", inputs = new { commits = from, releases = from } }
            });
            response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("createdSources").EnumerateArray()
                .Select(c => c.GetProperty("name").GetString()!).ToList();
        }

        (await CreateAsync("Release notes", "app")).Should().Equal("Commits", "Releases");
        (await CreateAsync("  Mobile   app ", "ios")).Should().Equal("Commits (Mobile app)", "Releases (Mobile app)");
        (await CreateAsync("Mobile app", "android")).Should().Equal("Commits (Mobile app) 2", "Releases (Mobile app) 2");
        (await CreateAsync("Release notes again", "app")).Should().BeEmpty();
        h.Sources.Sources.Select(s => s.Name).Should().OnlyHaveUniqueItems();
    }

    private static Dictionary<string, object> Inputs(string key) =>
        Filled[key].ToDictionary(p => p.Key, p => (object)new { config = p.Value });

    [Theory]
    [MemberData(nameof(NewTemplates))]
    public async Task EachNewTemplate_RunsItsFirstFills_AgainstFakeSources(string key)
    {
        var setup = new Setup();
        await using var h = setup.Harness();
        var template = new TemplateCatalog().Find(key)!;
        // A source of the project for each slot, with a snapshot that lists two items.
        var inputs = new Dictionary<string, object>();
        foreach (var slot in template.Slots)
        {
            var source = new Source(h.Roadmap.Id, slot.Connector!.Value, $"Fake {slot.Slot}", "{}");
            h.Sources.Sources.Add(source);
            h.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow.AddMinutes(-5), $"What {slot.Slot} says.", $"h-{slot.Slot}", null,
                [$"{slot.Slot}-1", $"{slot.Slot}-2"], null, null,
                [
                    new SourceSnapshotItem($"{slot.Slot}-1", $"First from {slot.Slot}", "https://example.com/1", DateTimeOffset.UtcNow.AddHours(-2), "One"),
                    new SourceSnapshotItem($"{slot.Slot}-2", $"Second from {slot.Slot}", "https://example.com/2", DateTimeOffset.UtcNow.AddHours(-1), "Two")
                ]));
            inputs[slot.Slot!] = new { sourceId = source.Id };
        }

        var created = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = template.Name, content = new { templateKey = key, inputs }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await WorkAsync(h);

        var sections = h.Store.Sections.Where(s => s.DocumentId == doc).ToList();
        foreach (var section in sections)
        {
            var runs = h.Runs.Runs.Where(r => r.SectionId == section.Id).ToList();
            runs.Should().NotBeEmpty($"{section.Title} had its first fill");
            switch (section.Mode)
            {
                case LiveSectionMode.AddItems:
                    // The built-in format: the newest entries of what it reads, as one suggestion, with no model call.
                    var slot = template.Sections.Single(t => t.Title == section.Title).Inputs.Single().Slot;
                    h.Store.Suggestions.Should().ContainSingle(s => s.SectionId == section.Id && s.IsPending)
                        .Which.Summary.Should().Be("Added 2 new items.");
                    var entries = h.Collab.Patches.Where(p => p.Request.SectionId == section.Id).SelectMany(p => p.Request.Edits).Single().Markdown;
                    entries.Should().Contain($"Second from {slot}").And.Contain($"First from {slot}");
                    break;
                case LiveSectionMode.KeepCurrent:
                    // AI is off on this server: it waits, and isn't failing.
                    runs.Should().OnlyContain(r => r.Status == SectionRunStatus.Skipped && r.Error == "AI is off on this server.");
                    section.State.Should().NotBe(LiveSectionState.Failing);
                    break;
                case LiveSectionMode.Watch:
                    section.LastInputsHash.Should().NotBeNull("its first fill recorded what it compares against");
                    section.State.Should().Be(LiveSectionState.UpToDate);
                    break;
            }
        }
    }

    [Theory]
    [InlineData("team-digest", ConnectorType.Slack, "Slack channel reads through the project's Slack account")]
    [InlineData("sprint-status-jira", ConnectorType.Jira, "Jira query for the sprint's open issues reads through the project's Jira account")]
    [InlineData("sprint-status-linear", ConnectorType.Linear, "Linear team for open issues (its key) reads through the project's Linear account")]
    public async Task WithoutTheProjectsAccount_ANewSourceThatReadsThroughIt_Is400_AndNothingIsLeft(string key, ConnectorType provider, string message)
    {
        var setup = new Setup();
        await using var h = setup.Harness(AllSetUp());
        // Every other account, and this one needing reconnecting, which doesn't count either.
        setup.Connect(h.Roadmap.Id, refused: false,
            [.. new[] { ConnectorType.Slack, ConnectorType.Jira, ConnectorType.Linear }.Where(p => p != provider)]);
        setup.Connect(h.Roadmap.Id, refused: true, provider);
        // Another project's account doesn't count.
        setup.Connect(h.Elsewhere.Id);

        var response = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Status", content = new { templateKey = key, inputs = Inputs(key) }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = (await MessagesAsync(response)).Should().ContainSingle().Subject;
        problem.Should().Contain(message).And.EndWith($"connect {ConnectorProviders.NameOf(provider)} in its sources first.");
        h.Documents.Documents.Should().BeEmpty();
        h.Sources.Sources.Should().BeEmpty();
        h.Store.Sections.Should().BeEmpty();
        h.Jobs.Jobs.Should().BeEmpty();

        // Connected again, the same request goes through.
        setup.Accounts.Accounts.Single(a => a.RefusedAt is not null).RefusedAt = null;
        (await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Status", content = new { templateKey = key, inputs = Inputs(key) }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("policy-page", "Google Drive sources aren't set up on this server.")]
    [InlineData("inbox-digest", "Email sources aren't set up on this server.")]
    public async Task ATemplateWhoseConnectorIsntSetUp_Is400_ForANewSource_AndNothingIsCreated(
        string key, string message)
    {
        var setup = new Setup();
        await using var h = setup.Harness();
        setup.Connect(h.Roadmap.Id);

        var response = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Digest", content = new { templateKey = key, inputs = Inputs(key) }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await MessagesAsync(response)).Should().Equal(message);
        h.Documents.Documents.Should().BeEmpty();
        h.Sources.Sources.Should().BeEmpty();
        h.Jobs.Jobs.Should().BeEmpty();
        h.Store.Sections.Should().BeEmpty();
    }

    [Fact]
    public async Task ASlotFilledWithAnExistingSource_NeedsNoAccountCheck()
    {
        var setup = new Setup();
        await using var h = setup.Harness(AllSetUp());
        // The project has no Slack account any more, but its channel source is still there; it says so when checked.
        var channel = new Source(h.Roadmap.Id, ConnectorType.Slack, "General", """{"channel":"C0123ABCD"}""");
        h.Sources.Sources.Add(channel);

        var response = await h.As(h.Member).PostAsJsonAsync(h.Url("documents"), new
        {
            projectId = h.Roadmap.Id, title = "Digest", content = new { templateKey = "team-digest", inputs = new { channel = new { sourceId = channel.Id } } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        h.Sources.Sources.Should().ContainSingle();
    }

    /// <summary>The messages of a 400 validation error.</summary>
    private static async Task<List<string>> MessagesAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").EnumerateObject()
        .SelectMany(member => member.Value.EnumerateArray()).Select(message => message.GetString()!).ToList();

    /// <summary>Runs every job that is due, as the worker would.</summary>
    private static async Task WorkAsync(LiveSectionsApiHarness h)
    {
        foreach (var job in h.Jobs.Jobs.Where(j => j.Status == UpdateJobStatus.Queued))
            TestJobs.MakeDue(job);
        var processor = new Arxtic.Application.Worker.JobProcessorService(
            h.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new Arxtic.Application.Worker.WorkerOptions()),
            h.Factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Arxtic.Application.Worker.JobProcessorService>>());
        for (var i = 0; i < 10 && await processor.ProcessCycleAsync(default); i++)
        {
        }
    }
}
