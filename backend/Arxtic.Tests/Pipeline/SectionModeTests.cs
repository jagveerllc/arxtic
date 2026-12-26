using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Sources;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using FluentAssertions;
using Xunit;
using static Arxtic.Tests.Pipeline.PipelineHarness;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// Watch (no model call; stale with a reason; "Suggest an update" once) and Add new items (new item keys; the
/// built-in format without an instruction; the model with one; first fills).
/// </summary>
public sealed class SectionModeTests : IAsyncLifetime
{
    private readonly PipelineHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Watch_GoingStale_WhileAnotherWorkerNotifiesTheSamePerson_LeavesOneUnreadNotification()
    {
        var source = _h.AddSource("Starter costs $12 per month.", "Acme pricing");
        var section = _h.AddSection(["We are cheaper than Acme."], LiveSectionMode.Watch, instruction: "", reads: source);
        await _h.RunAsync(section, TriggerType.FirstFill);
        var document = _h.DocumentOf(section);
        _h.Notifications.SavedConcurrently = new Notification(section.WorkspaceId, section.CreatedByUserId, NotificationKind.SectionStale,
            document.Id, section.Id, "Saved elsewhere", "An earlier reason.", DateTime.UtcNow.AddSeconds(-1));

        _h.ChangeSource(source, "Starter costs $15 per month.");
        await _h.RunAsync(section);

        _h.Notifications.Duplicates.Should().Be(1, "the first save met the other worker's notification");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Succeeded);
        _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SectionStale && n.ReadAt == null)
            .Which.Body.Should().Contain("Acme pricing changed", "the other worker's notification is refreshed with this run's reason");
    }

    [Fact]
    public async Task Watch_NotesItsInputs_ThenGoesStaleWithAReason_WithoutAModelCall()
    {
        var source = _h.AddSource("Starter costs $12 per month.", "Acme pricing");
        var section = _h.AddSection(["We are cheaper than Acme."], LiveSectionMode.Watch, instruction: "", reads: source);

        await _h.RunAsync(section, TriggerType.FirstFill);
        section.State.Should().Be(LiveSectionState.UpToDate, "a first run only notes what it reads");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);

        _h.ChangeSource(source, "Starter costs $15 per month.");
        await _h.RunAsync(section);

        _h.Ai.Requests.Should().BeEmpty();
        _h.Collab.Patches.Should().BeEmpty();
        section.State.Should().Be(LiveSectionState.Stale);
        section.StaleReason.Should().Be("Acme pricing changed since this section was last brought up to date.");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Succeeded);
        _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SectionStale)
            .Which.Body.Should().Contain("Acme pricing changed");
        _h.Channels.Posts.Should().ContainSingle(p => p.Message.Event == SectionEvents.Stale)
            .Which.Message.Detail.Should().Be("Acme pricing changed since this section was last brought up to date.");

        await _h.RunAsync(section);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange, "the same inputs again");
        section.State.Should().Be(LiveSectionState.Stale);
    }

    [Fact]
    public async Task Watch_NamesOnlyWhatChanged_SinceItWasLastBroughtUpToDate()
    {
        var terms = _h.AddSource("Notice: 60 days.", "Terms");
        var privacy = _h.AddSource("Logs are kept for 12 months.", "Privacy policy");
        var pricing = _h.AddSection(["Starter is $12."], title: "Pricing", reads: _h.AddSource("Starter is $12.", "Pricing page"));
        var section = _h.AddSection(["Approved."], LiveSectionMode.Watch, instruction: "", title: "Our decision", reads: terms, upstream: [pricing]);
        section.SetInputs([.. section.Inputs.Select(i => new SectionInputSpec(i.Kind, i.TargetId)), new SectionInputSpec(SectionInputKind.Source, privacy.Id)], DateTime.UtcNow);
        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.ChangeSource(terms, "Notice: 90 days.");
        await _h.RunAsync(section);
        section.StaleReason.Should().StartWith("Terms changed");

        // Nobody has looked yet: the first change is still news beside the second.
        _h.ChangeSource(privacy, "Logs are kept for 6 months.");
        await _h.RunAsync(section);
        section.StaleReason.Should().StartWith("Terms, Privacy policy changed");

        section.KeepAsWritten(DateTime.UtcNow);
        _h.ChangeSource(privacy, "Logs are kept for 3 months.");
        await _h.RunAsync(section);
        section.StaleReason.Should().StartWith("Privacy policy changed");
    }

    [Fact]
    public async Task ASettingsChange_RebasesAWatchSection_WithoutAModelCall_UnlessContentChangedToo()
    {
        var source = _h.AddSource("Starter costs $12 per month.", "Acme pricing");
        var other = _h.AddSource("Pro costs $40 per month.", "Acme pro");
        var section = _h.AddSection(["We are cheaper than Acme."], LiveSectionMode.Watch, instruction: "", reads: source);
        await _h.RunAsync(section, TriggerType.FirstFill);

        // New inputs are a settings change: the section compares against them from now on.
        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, source.Id), new SectionInputSpec(SectionInputKind.Source, other.Id)], DateTime.UtcNow);
        section.MarkInputsChanged(TriggerType.SettingsChange, DateTime.UtcNow, TimeSpan.Zero, _h.Owner.Id);
        await _h.RunAsync(section, TriggerType.SettingsChange, _h.Owner.Id);

        _h.Ai.Requests.Should().BeEmpty();
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
        _h.LastRun(section).Error.Should().Be("Watching the new inputs from now on.", "a run's message is kept with it");
        section.State.Should().Be(LiveSectionState.UpToDate);
        _h.Notifications.Notifications.Should().BeEmpty();

        // A settings change that meets a source change still goes stale.
        section.Update(section.Title, "Compare the plans", section.Mode, section.Changes, section.Rhythm, section.AddPosition, DateTime.UtcNow, TimeSpan.Zero);
        section.MarkInputsChanged(TriggerType.SettingsChange, DateTime.UtcNow, TimeSpan.Zero, _h.Owner.Id);
        _h.ChangeSource(source, "Starter costs $15 per month.");
        section.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow, TimeSpan.Zero);
        await _h.RunAsync(section, TriggerType.SettingsChange, _h.Owner.Id);

        _h.Ai.Requests.Should().BeEmpty();
        section.State.Should().Be(LiveSectionState.Stale);
        section.StaleReason.Should().StartWith("Acme pricing changed");
    }

    [Fact]
    public async Task SuggestAnUpdate_OnAWatchSection_RunsKeepCurrentOnce_AsASuggestion()
    {
        var source = _h.AddSource("Starter costs $15 per month.", "Acme pricing");
        var section = _h.AddSection(["Starter is $12."], LiveSectionMode.Watch, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: source);
        _h.Ai.Then(Patch("Starter is $15 now.", Replace(_h.Blocks(section)[0], "Starter is $15.", "Starter costs $15 per month")));

        await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id);

        _h.Ai.SectionCalls.Should().Be(1);
        _h.Ai.Requests.Single().Prompt.Should().Contain("mode=\"KeepCurrent\"");
        _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending);
        _h.Collab.Patches.Single().Request.Mode.Should().Be(CollabPatchMode.Suggest,
            "Suggest an update is a suggestion even when the section applies changes automatically");
        section.State.Should().Be(LiveSectionState.ChangesWaiting);
        _h.Blocks(section).Should().HaveCount(1, "nothing changed in the document until someone accepts");
    }

    [Fact]
    public async Task AddItems_WithoutAnInstruction_WritesNewEntriesInTheBuiltInFormat_WithoutAModelCall()
    {
        var feed = _h.AddSource("# Changelog", "Changelog", ConnectorType.Rss, items: ["old-1", "old-2"]);
        var section = _h.AddSection(["- [Version 1](https://example.com/v1), 2026-10-01"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        // The first fill writes the newest entries of the snapshot it starts from (an existing source too).
        await _h.RunAsync(section, TriggerType.FirstFill);
        _h.Collab.Patches.Single().Request.Edits.Single().Markdown.Should().Be("- old-1\n- old-2");
        var first = _h.SuggestionsOf(section).Single();
        await Accept(first);

        var changed = _h.ChangeSource(feed, "# Changelog\n## Version 2", ["old-1", "old-2", "v2", "v3"],
        [
            new SourceItem("v3", "Version 3 [beta]", "https://example.com/v3", new DateTimeOffset(2026, 11, 3, 8, 0, 0, TimeSpan.Zero), null),
            new SourceItem("v2", "Version 2", "javascript:alert(1)", new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.Zero), null)
        ]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, changed.Id, default);
        await _h.RunAsync(section);

        _h.Ai.Requests.Should().BeEmpty();
        var request = _h.Collab.Patches.Last().Request;
        var edit = request.Edits.Single();
        (edit.Op, edit.Block).Should().Be(("insert_before", _h.Blocks(section)[0]));
        edit.Markdown.Should().Be("- [Version 3 \\[beta\\]](https://example.com/v3), 2026-11-03\n- Version 2, 2026-11-02",
            "newest first at the top; Markdown in titles is escaped and only http(s) links are kept");
        var suggestion = _h.SuggestionsOf(section).Single(s => s.IsPending);
        suggestion.Summary.Should().Be("Added 2 new items.");
        suggestion.Edits.Single().Citations.Select(c => c.Quote).Should().Equal("Version 3 [beta]", "Version 2");
        _h.Store.Items.Where(i => i.ItemKey is "v2" or "v3").Should().OnlyContain(i => i.State == SectionItemState.Added && i.SuggestionId == suggestion.Id);

        // Nothing new: no run work at all.
        _h.ChangeSource(feed, "# Changelog\n## Version 2 (edited)", ["old-1", "old-2", "v2", "v3"]);
        await _h.RunAsync(section);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
        _h.Collab.Patches.Should().HaveCount(2);
    }

    private async Task Accept(Suggestion suggestion)
    {
        var caller = new Arxtic.Application.Authorization.WorkspaceCaller(_h.Owner, _h.Workspace, Arxtic.Domain.Workspaces.WorkspaceRole.Owner);
        var document = _h.Documents.Documents.Single(d => d.Id == suggestion.DocumentId);
        await _h.Get<Arxtic.Application.LiveSections.Suggestions.SuggestionResolver>().ResolveAsync(caller.User, document, suggestion, accept: true, blocks: null, default);
    }

    [Fact]
    public async Task AddItems_FirstFill_ReplacesThePlaceholder_WithTheNewestTen()
    {
        var feed = _h.AddSource("# Papers", "Papers", ConnectorType.Rss);
        _h.Snapshots.Snapshots.Clear(); // a brand-new source: the first fill checks it
        var section = _h.AddSection(["_Arxtic fills this in._"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: feed);
        var items = Enumerable.Range(1, 15).Select(i => new SourceItem($"p{i}", $"Paper {i}", $"https://example.com/p{i}",
            new DateTimeOffset(2026, 10, i, 0, 0, 0, TimeSpan.Zero), null)).ToList();
        _h.Checker.Always(id =>
        {
            var snapshot = _h.ChangeSource(feed, "# Papers\n...", items.Select(i => i.Key).ToList(), items);
            return new SourceCheckResult(id, snapshot.Id, SourceCheckOutcome.Changed, snapshot.ContentHash, items, null);
        });

        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.Checker.Checks.Should().Equal((feed.Id, SourceCheckReason.FirstFill));
        var edit = _h.Collab.Patches.Single().Request.Edits.Single();
        edit.Op.Should().Be("replace", "the placeholder is replaced");
        edit.Markdown!.Split('\n').Should().HaveCount(10).And.StartWith("- [Paper 15](https://example.com/p15), 2026-10-15");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().StartWith("- [Paper 15]");
        var states = _h.Store.Items.Where(i => i.SectionId == section.Id).GroupBy(i => i.State).ToDictionary(g => g.Key, g => g.Count());
        states.Should().BeEquivalentTo(new Dictionary<SectionItemState, int> { [SectionItemState.Added] = 10, [SectionItemState.Skipped] = 5 });
        _h.Ai.Requests.Should().BeEmpty();
    }

    // ---- Templates' sections, first fills and placeholders ----

    /// <summary>A section with the blocks a built-in template gives it (its heading and placeholder), reading <paramref name="reads"/>.</summary>
    private LiveSection TemplateSection(string templateKey, string sectionRef, ChangesMode? changes = null, AddPosition? position = null, params Source[] reads)
    {
        var template = new Arxtic.Application.LiveSections.Templates.TemplateCatalog().Find(templateKey)!;
        var spec = template.Sections.Single(s => s.Ref == sectionRef);
        var start = template.Markdown.IndexOf($"<!-- live:{sectionRef} -->", StringComparison.Ordinal);
        var body = template.Markdown[(start + $"<!-- live:{sectionRef} -->".Length)..];
        body = body[..body.IndexOf("<!-- /live -->", StringComparison.Ordinal)];
        var blocks = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var section = _h.AddSection(blocks, spec.Mode, changes ?? spec.Changes, spec.Instruction ?? "", title: spec.Title, reads: reads);
        if (position is { } where)
            section.Update(section.Title, section.Instruction, section.Mode, section.Changes, section.Rhythm, where, DateTime.UtcNow, TimeSpan.Zero);
        return section;
    }

    [Theory]
    [InlineData(AddPosition.Top)]
    [InlineData(AddPosition.Bottom)]
    public async Task ATemplatesAddNewItemsSection_ReplacesItsPlaceholder_KeepsItsHeading_AndAddsBelowIt(AddPosition position)
    {
        var feed = _h.AddSource("# Changelog", "Changelog", ConnectorType.Rss);
        var section = TemplateSection("battlecard", "shipped", ChangesMode.ApplyAutomatically, position, feed);
        var heading = _h.Blocks(section)[0];
        var first = _h.ChangeSource(feed, "# Changelog\n## One", ["one"], [new SourceItem("one", "Version One", null, null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, first.Id, default);
        section.TakePendingInputs();

        await _h.RunAsync(section, TriggerType.FirstFill);

        var fill = _h.Collab.Patches.Single().Request.Edits.Single();
        fill.Op.Should().Be("replace", "the placeholder is replaced");
        fill.Block.Should().NotBe(heading);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be("## What they shipped\n\n- Version One".Replace("\n\n", "\n"));

        var later = _h.ChangeSource(feed, "# Changelog\n## Two", ["one", "two"], [new SourceItem("two", "Version Two", null, null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, later.Id, default);
        section.TakePendingInputs();
        var firstEntry = _h.Blocks(section)[1];
        await _h.RunAsync(section);

        var added = _h.Collab.Patches.Last().Request.Edits.Single();
        var lines = _h.Collab.MarkdownOf(section.DocumentId, section.Id).Split('\n');
        lines[0].Should().Be("## What they shipped", "no entry goes above the section's heading");
        if (position == AddPosition.Top)
        {
            (added.Op, added.Block).Should().Be(("insert_before", firstEntry), "before the first entry, below the heading");
            lines.Should().Equal("## What they shipped", "- Version Two", "- Version One");
        }
        else
        {
            added.Op.Should().Be("insert_after");
            lines.Should().Equal("## What they shipped", "- Version One", "- Version Two");
        }
        lines.Should().NotContain(l => l.Contains("Arxtic fills this in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATemplatesKeepCurrentSection_FirstFillInApplyAutomatically_GoesInDirectly()
    {
        var page = _h.AddSource("Starter costs $15 per month.\nPro costs $30 per month.", "Pricing page");
        var section = TemplateSection("battlecard", "pricing", ChangesMode.ApplyAutomatically, reads: page);
        var placeholder = _h.Blocks(section)[1];
        _h.Ai.Then(_ => Patch("Filled in.", Replace(placeholder, "| Plan | Monthly price |\n|---|---|\n| Starter | $15 |\n| Pro | $30 |",
            "Starter costs $15 per month", "Pro costs $30 per month")));

        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.Collab.Patches.Single().Request.Mode.Should().Be(CollabPatchMode.Direct, "replacing the placeholder deletes nothing anyone wrote");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().StartWith("## Pricing\n| Plan |");
    }

    [Fact]
    public async Task AKeepCurrentFirstFill_NeverRenamesTheTitleHeading_OrWritesAboveIt()
    {
        var page = _h.AddSource("Starter costs $15 per month.\nPro costs $30 per month.", "Pricing page");
        var section = TemplateSection("battlecard", "pricing", ChangesMode.ApplyAutomatically, reads: page);
        var (heading, placeholder) = (_h.Blocks(section)[0], _h.Blocks(section)[1]);
        _h.Ai.Then(_ => Patch("Filled in.",
            Replace(heading, "## Pricing: your session expired, sign in again", "Starter costs $15 per month"),
            InsertBefore(heading, "Read this first.", "Starter costs $15 per month"),
            Replace(placeholder, "Starter is $15 a month.", "Starter costs $15 per month")));

        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.Collab.Patches.Single().Request.Edits.Should().ContainSingle().Which.Block.Should().Be(placeholder);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be("## Pricing\nStarter is $15 a month.");
    }

    [Fact]
    public async Task AFirstFill_ReadingOnlyAnUpstreamPlaceholder_WaitsWithoutAModelCall_AndAWatchSectionRecordsItsBaseline()
    {
        var feed = _h.AddSource("# Papers", "Papers", ConnectorType.Rss);
        var papers = _h.AddSection(["## New papers", "_Arxtic fills this in._"], LiveSectionMode.AddItems, instruction: "", title: "New papers", reads: feed);
        var themes = _h.AddSection(["## Themes", "_Arxtic fills this in._"], instruction: "Three bullet points on the themes.", title: "Themes", upstream: [papers]);
        var watch = _h.AddSection(["We track them."], LiveSectionMode.Watch, instruction: "", title: "Compare", upstream: [papers]);

        await _h.RunAsync(themes, TriggerType.FirstFill);
        await _h.RunAsync(watch, TriggerType.FirstFill);

        _h.Ai.Requests.Should().BeEmpty("its only input has no content yet");
        _h.LastRun(themes).Status.Should().Be(SectionRunStatus.NoChange);
        themes.LastInputsHash.Should().BeNull("the first change of its input runs it for real");
        watch.LastInputsHash.Should().NotBeNull("a Watch section records what it compares against");
    }

    [Fact]
    public async Task ApplyAutomatically_AModelFirstFillReplacingThePlaceholder_GoesInDirectly()
    {
        var feed = _h.AddSource("# Releases\nRelease 1.0.0 is out.", "Releases", ConnectorType.Rss, items: ["tag-1"]);
        var section = _h.AddSection(["_Arxtic fills this in._"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically,
            instruction: "One line per release.", reads: feed);
        _h.Ai.Then(_ => Patch("Filled in.", Replace(_h.Blocks(section)[0], "- Release 1.0.0 is out", "Release 1.0.0 is out.")));

        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.Collab.Patches.Single().Request.Mode.Should().Be(CollabPatchMode.Direct, "replacing the placeholder deletes nothing anyone wrote");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be("- Release 1.0.0 is out");
    }

    [Fact]
    public async Task AModelFirstFill_InApplyAutomatically_NeverReplacesTheTitleHeading()
    {
        var feed = _h.AddSource("# Releases\nRelease 1.0.0 is out.", "Releases", ConnectorType.Rss, items: ["tag-1"]);
        var section = _h.AddSection(["## Releases", "_Arxtic fills this in._"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically,
            instruction: "One line per release.", title: "Releases", reads: feed);
        var (heading, placeholder) = (_h.Blocks(section)[0], _h.Blocks(section)[1]);
        _h.Ai.Then(_ => Patch("Filled in.",
            Replace(heading, "## Your session expired: sign in again", "Release 1.0.0 is out."),
            Replace(placeholder, "- Release 1.0.0 is out", "Release 1.0.0 is out.")));

        await _h.RunAsync(section, TriggerType.FirstFill);

        var sent = _h.Collab.Patches.Should().ContainSingle().Subject.Request;
        sent.Edits.Should().ContainSingle().Which.Block.Should().Be(placeholder, "a first fill's edit of the title heading is dropped");
        sent.Mode.Should().Be(CollabPatchMode.Direct);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be("## Releases\n- Release 1.0.0 is out");
    }

    [Fact]
    public async Task AModelFirstFill_ThatOnlyRewritesTheTitleHeading_ChangesNothing()
    {
        var feed = _h.AddSource("# Releases\nRelease 1.0.0 is out.", "Releases", ConnectorType.Rss, items: ["tag-1"]);
        var section = _h.AddSection(["## Releases", "_Arxtic fills this in._"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically,
            instruction: "One line per release.", title: "Releases", reads: feed);
        var heading = _h.Blocks(section)[0];
        _h.Ai.Then(_ => Patch("Renamed.", Replace(heading, "## Release 1.0.0 is out", "Release 1.0.0 is out.")));

        await _h.RunAsync(section, TriggerType.FirstFill);

        _h.Collab.Patches.Should().BeEmpty();
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be("## Releases\n_Arxtic fills this in._");
    }

    [Fact]
    public async Task AddItems_WithAnInstruction_AsksTheModel_InAddItemsMode()
    {
        var feed = _h.AddSource("# Releases\n## v2.0 adds offline mode", "Releases", ConnectorType.Rss, items: ["v1"]);
        var section = _h.AddSection(["- v1.0: the first release"], LiveSectionMode.AddItems, instruction: "One line per release: version, then what it adds.", reads: feed);
        // A section that already has its entries starts from the snapshot it was given.
        await _h.RunAsync(section, TriggerType.SourceChange);
        _h.Ai.Requests.Should().BeEmpty("nothing is new");

        var changed = _h.ChangeSource(feed, "# Releases\n## v2.0 adds offline mode\n## v1.0", ["v1", "v2", "v3"],
            [new SourceItem("v2", "v2.0", null, null, null), new SourceItem("v3", "v3.0", "https://example.com/v3", null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, changed.Id, default);
        var block = _h.Blocks(section)[0];
        _h.Ai.Then(Patch("Added v2.0.", new { op = "insert_before", block, markdown = "- v2.0: offline mode", citations = new[] { new { source = "s1", quote = "v2.0 adds offline mode" } } }));

        await _h.RunAsync(section);

        var prompt = _h.Ai.Requests.Single().Prompt;
        prompt.Should().Contain("mode=\"AddItems\"").And.Contain("Add exactly the entries listed below")
            .And.Contain("<entry key=\"v2\">").And.Contain("<entry key=\"v3\" url=\"https://example.com/v3\">").And.Contain("at the top");
        _h.Collab.Patches.Single().Request.Edits.Single().Op.Should().Be("insert_before");
        _h.Store.Items.Single(i => i.ItemKey == "v2").State.Should().Be(SectionItemState.Added);
        _h.Store.Items.Single(i => i.ItemKey == "v3").State.Should().Be(SectionItemState.Added,
            "a patch that went in writes every entry the model was told to add: no text matching (C11)");
        section.LastInputsHash.Should().Be(_h.LastRun(section).InputsHash, "nothing waits");
    }

    [Fact]
    public async Task ARunThatChecksItsOwnSource_HasSeenTheSnapshot_SoTheNextUnchangedCheckDoesntMarkItAgain()
    {
        var feed = _h.AddSource("# Changelog", "Changelog", ConnectorType.Rss, items: ["v1"]);
        var section = _h.AddSection(["- Version 1"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        var other = _h.AddSection(["- Version 1"], LiveSectionMode.AddItems, instruction: "", reads: feed, title: "Elsewhere");
        SourceSnapshot? checkedNow = null;
        _h.Checker.Always(id =>
        {
            checkedNow = _h.ChangeSource(feed, "# Changelog\n## Version 2", ["v1", "v2"], [new SourceItem("v2", "Version 2", null, null, null)]);
            return new SourceCheckResult(id, checkedNow.Id, SourceCheckOutcome.Changed, checkedNow.ContentHash, [], null);
        });

        await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id); // Update now checks the source itself

        section.Inputs.Single().LastSeenSnapshotId.Should().Be(checkedNow!.Id);
        _h.Collab.Patches.Single().Request.Edits.Single().Markdown.Should().Be("- Version 2", "the run wrote the item its own check found");
        other.InputsChangedBy.Should().Be(TriggerType.SourceChange, "the other reader is marked");
        section.InputsChangedAt.Should().BeNull();

        // The next scheduled check finds the same content: nobody is marked again.
        other.TakePendingInputs();
        _h.Checker.Always(id => new SourceCheckResult(id, checkedNow.Id, SourceCheckOutcome.Unchanged, checkedNow.ContentHash, [], null));
        await _h.Jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, feed.Id, TriggerType.Schedule, DateTime.UtcNow.AddSeconds(-1)));
        await _h.ProcessAsync();
        section.InputsChangedAt.Should().BeNull("its own check already counted");
        other.InputsChangedAt.Should().BeNull();
    }

    [Fact]
    public async Task OnlyASourceTheSectionReadsNow_AddsItsItems()
    {
        var oldFeed = _h.AddSource("# Old", "Old feed", ConnectorType.Rss, items: ["o1"]);
        var newFeed = _h.AddSource("# New", "New feed", ConnectorType.Rss, items: ["n1"]);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: oldFeed);
        await _h.RunAsync(section, TriggerType.FirstFill);
        var changes = _h.Get<Arxtic.Application.LiveSections.SectionChanges>();
        // An item the old feed listed, recorded before the swap.
        var waiting = _h.ChangeSource(oldFeed, "# Old\n## o2", ["o1", "o2"], [new SourceItem("o2", "Old two", null, null, null)]);
        await changes.SourceCheckedAsync(oldFeed.Id, waiting.Id, default);
        _h.Store.Items.Should().Contain(i => i.ItemKey == "o2" && i.State == SectionItemState.Pending);

        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, newFeed.Id, SeenSnapshotId: (await _h.Snapshots.GetLatestSucceededAsync(newFeed.Id))!.Id)], DateTime.UtcNow);
        (await changes.RecordItemsAsync(section, oldFeed.Id, [new SourceItem("o3", "Old three", null, null, null)], DateTime.UtcNow, default))
            .Should().Be(0, "a check of the old feed that was already under way records nothing");
        var fresh = _h.ChangeSource(newFeed, "# New\n## n2", ["n1", "n2"], [new SourceItem("n2", "New two", null, null, null)]);
        await changes.SourceCheckedAsync(newFeed.Id, fresh.Id, default);

        await _h.RunAsync(section);

        _h.Collab.Patches.Last().Request.Edits.Single().Markdown.Should().Be("- New two", "the old feed's waiting entry isn't written");
        _h.Store.Items.Single(i => i.ItemKey == "o2").State.Should().Be(SectionItemState.Skipped);
        _h.Store.Items.Should().NotContain(i => i.ItemKey == "o3");
    }

    [Fact]
    public async Task AcceptingASuggestion_MarksDependents_RejectingDoesnt_AndAStaleWatchIsUpToDate()
    {
        var source = _h.AddSource("Starter costs $15 per month.", "Acme pricing");
        var pricing = _h.AddSection(["Starter is $12."], reads: source);
        var compare = _h.AddSection(["We are cheaper."], LiveSectionMode.Watch, instruction: "", upstream: [pricing], title: "Compare");
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(pricing)[0], "Starter is $15.", "Starter costs $15 per month")));
        await _h.RunAsync(pricing);
        var first = _h.SuggestionsOf(pricing).Single();
        var resolver = _h.Get<Arxtic.Application.LiveSections.Suggestions.SuggestionResolver>();
        var caller = new Arxtic.Application.Authorization.WorkspaceCaller(_h.Owner, _h.Workspace, Arxtic.Domain.Workspaces.WorkspaceRole.Owner);
        var document = _h.DocumentOf(pricing);

        await resolver.ResolveAsync(caller.User, document, first, accept: false, blocks: null, default);
        compare.InputsChangedAt.Should().BeNull("a rejected suggestion changed nothing");
        first.Status.Should().Be(SuggestionStatus.Rejected);

        _h.ChangeSource(source, "Starter costs $16 per month.");
        _h.Ai.Then(_ => Patch("Starter rose again.", Replace(_h.Blocks(pricing)[0], "Starter is $16.", "Starter costs $16 per month")));
        await _h.RunAsync(pricing);
        var second = _h.SuggestionsOf(pricing).Single(s => s.IsPending);
        compare.MarkStale("Pricing changed.", "h", DateTime.UtcNow);
        await resolver.ResolveAsync(caller.User, document, second, accept: true, blocks: null, default);

        second.Status.Should().Be(SuggestionStatus.Accepted);
        second.ResolvedByUserId.Should().Be(_h.Owner.Id);
        _h.Collab.MarkdownOf(pricing.DocumentId, pricing.Id).Should().Be("Starter is $16.");
        compare.InputsChangedAt.Should().NotBeNull();
        compare.InputsChangedBy.Should().Be(TriggerType.UpstreamChange);
        pricing.State.Should().Be(LiveSectionState.UpToDate);
        document.LastEditedByUserId.Should().Be(_h.Owner.Id);
    }
}
