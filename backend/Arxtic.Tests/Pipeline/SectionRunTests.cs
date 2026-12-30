using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Runs;
using Arxtic.Application.Sources;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Xunit;
using static Arxtic.Tests.Pipeline.PipelineHarness;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// Section runs (CONTRACTS C11) through the job processor, with a scripted model: no model call when the inputs haven't
/// changed; a change becomes a suggestion, or is applied directly with versions; the C8 verdicts and guardrails;
/// superseding; conflicts; usage; and the run's states.
/// </summary>
public sealed class SectionRunTests : IAsyncLifetime
{
    private const string Pricing = "Starter costs $12 per month.\nPro costs $30 per month.";
    private const string Raised = "Starter costs $15 per month.\nPro costs $30 per month.";
    private const string Table = "| Plan | Price |\n|---|---|\n| Starter | $12 |\n| Pro | $30 |";
    private const string NewTable = "| Plan | Price |\n|---|---|\n| Starter | $15 |\n| Pro | $30 |";

    private readonly PipelineHarness _h = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task UnchangedInputs_FinishAsNoChange_WithoutAModelCall()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(NoPatch);

        var first = await _h.RunAsync(section);
        var second = await _h.RunAsync(section);

        _h.Ai.SectionCalls.Should().Be(1, "the second run's inputs hash is the first's");
        first.Status.Should().Be(UpdateJobStatus.Done);
        second.Status.Should().Be(UpdateJobStatus.Done);
        second.Phase.Should().Be("no_change");
        var run = _h.LastRun(section);
        run.Status.Should().Be(SectionRunStatus.NoChange);
        run.Error.Should().Be("The inputs haven't changed.");
        run.PromptTokens.Should().Be(0);
        _h.Collab.Patches.Should().BeEmpty();
        _h.Usage.Committed.Should().ContainSingle("only the first run called the model");
        section.State.Should().Be(LiveSectionState.UpToDate);
        section.LastInputsHash.Should().Be(run.InputsHash);
        section.Inputs.Single().LastSnapshotId.Should().Be(_h.Snapshots.Snapshots.Single().Id);
    }

    [Fact]
    public async Task AChange_BecomesASuggestion_WithItsCitations_AndTheSectionWaits()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], reads: source);
        var block = _h.Blocks(section)[0];
        _h.Ai.Then(Patch("Starter rose from $12 to $15.", Replace(block, NewTable, "Starter costs $15 per month")));

        var job = await _h.RunAsync(section, TriggerType.SourceChange, _h.Owner.Id);

        job.Status.Should().Be(UpdateJobStatus.Done);
        var (documentId, request) = _h.Collab.Patches.Should().ContainSingle().Subject;
        documentId.Should().Be(section.DocumentId);
        request.Mode.Should().Be(CollabPatchMode.Suggest);
        request.SupersedeIds.Should().BeEmpty("the section has no earlier suggestion to replace");
        request.Edits.Single().BaseHash.Should().Be(LiveCollabClient.Hash(Table), "the base is the block the model read");

        var suggestion = _h.SuggestionsOf(section).Should().ContainSingle().Subject;
        suggestion.Status.Should().Be(SuggestionStatus.Pending);
        suggestion.Summary.Should().Be("Starter rose from $12 to $15.");
        suggestion.AuthorKind.Should().Be(SuggestionAuthorKind.Section);
        suggestion.Blocks.Should().Contain(block);
        var edit = suggestion.Edits.Single();
        (edit.Op, edit.Verdict, edit.Status).Should().Be(("replace", SuggestionEditVerdict.Ok, SuggestionEditStatus.Pending));
        var citation = edit.Citations.Single();
        citation.SourceId.Should().Be(source.Id);
        citation.Quote.Should().Be("Starter costs $15 per month");
        citation.Url.Should().Be("https://example.com/pricing");
        citation.Verified.Should().BeTrue();

        var run = _h.LastRun(section);
        run.Status.Should().Be(SectionRunStatus.Succeeded);
        run.SuggestionId.Should().Be(suggestion.Id);
        run.ModelName.Should().Be("test-model");
        (run.PromptTokens + run.OutputTokens).Should().Be(1200);
        _h.Usage.Committed.Should().Equal(($"generation-run:{run.Id}", 1200L));
        _h.Ai.Requests.Single().Prompt.Should().Contain($"<section id=\"{section.Id}\" mode=\"KeepCurrent\">")
            .And.Contain("<source key=\"s1\" name=\"Pricing page\"");

        section.State.Should().Be(LiveSectionState.ChangesWaiting);
        section.PendingSuggestions.Should().Be(1);
        section.LastChangedAt.Should().BeNull("nothing went in yet");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be(Table, "a suggestion doesn't change the accepted text");
        var notification = _h.Notifications.Notifications.Should().ContainSingle().Subject;
        (notification.Kind, notification.UserId, notification.SectionId).Should().Be((NotificationKind.ChangesWaiting, _h.Owner.Id, section.Id));
        notification.Body.Should().Contain("Starter rose from $12 to $15.");
        var (_, post) = _h.Channels.Posts.Should().ContainSingle("the project's channel hears it too").Subject;
        (post.Event, post.Text, post.Detail).Should().Be(
            (SectionEvents.ChangesWaiting, $"Changes waiting for review in {section.Title}", "Starter rose from $12 to $15."));
        post.Url.Should().EndWith($"/d/{section.DocumentId}?panel=changes&suggestion={suggestion.Id}");
    }

    [Fact]
    public async Task AChosenModel_RunsTheSection_AndItsTokensCountItsMultiplier_UntilItIsNoLongerOffered()
    {
        _h.AiOptions.Models.Add(new AiModelOption { Id = "carbon-model", UsageMultiplier = 3m });
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], reads: source);
        section.SetModel("carbon-model", DateTime.UtcNow);
        _h.Ai.Then(Patch("Starter rose from $12 to $15.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));

        await _h.RunAsync(section, TriggerType.SourceChange, _h.Owner.Id);

        _h.Ai.Requests.Single().Model!.Id.Should().Be("carbon-model");
        var run = _h.LastRun(section);
        (run.ModelName, run.PromptTokens + run.OutputTokens).Should().Be(("carbon-model", 1200L), "the run keeps the provider's counts");
        _h.Usage.Committed.Should().Equal(($"generation-run:{run.Id}", 3600L));
        _h.Usage.Reserved.Single().Quantity.Should().BeGreaterThan(3 * Arxtic.Application.Usage.AiTokenEstimate.MaxOutputTokens - 1);

        _h.AiOptions.Models.Clear();
        _h.ChangeSource(source, Pricing);
        _h.Ai.Then(NoPatch);
        await _h.RunAsync(section, TriggerType.SourceChange, _h.Owner.Id);
        _h.Ai.Requests[^1].Model!.Id.Should().Be("test-model");
        section.AiModel.Should().Be("carbon-model", "the section keeps its choice");
        _h.LastRun(section).ModelName.Should().Be("test-model", "a model the server no longer offers runs the default");
        _h.Usage.Committed[^1].Quantity.Should().Be(1200L);
    }

    [Fact]
    public async Task SourcesThatDisagree_AreReadInTheirOrder_AndTheChangeWaitsForReview_EvenWhenApplyingAutomatically()
    {
        var page = _h.AddSource("Starter costs $15 per month.");
        var notes = _h.AddSource("Starter is still $12, says sales.", "Sales notes");
        var section = _h.AddSection(["Starter is $10."], changes: ChangesMode.ApplyAutomatically, reads: [page, notes]);
        var disagreeing = new
        {
            op = "replace", block = _h.Blocks(section)[0], markdown = "Starter is $15.",
            citations = new[] { new { source = "s1", quote = "Starter costs $15 per month" } },
            disagrees = new[] { new { source = "s2", quote = "Starter is still $12" } }
        };
        _h.Ai.Then(Patch("Starter rose.", disagreeing));

        await _h.RunAsync(section);

        var edit = Assert.Single(Assert.Single(_h.SuggestionsOf(section), s => s.IsPending).Edits);
        Assert.Equal((SuggestionEditVerdict.Flagged, "SourcesDisagree"), (edit.Verdict, Assert.Single(edit.Reasons)));
        Assert.Equal([("Pricing page", false), ("Sales notes", true)], edit.Citations.Select(c => (c.Name, c.Disagrees)));
        Assert.Contains("- s1: Pricing page", _h.Ai.Requests[^1].Prompt);

        // The other one first is a different question, although neither source changed.
        section.SetInputs([new(SectionInputKind.Source, notes.Id), new(SectionInputKind.Source, page.Id)], DateTime.UtcNow);
        _h.Ai.Then(NoPatch);
        await _h.RunAsync(section, TriggerType.SettingsChange);
        Assert.Contains("- s1: Sales notes", _h.Ai.Requests[^1].Prompt);
    }

    [Fact]
    public async Task ApplyAutomatically_AppliesOkEditsDirectly_WithVersions_AndMarksDependents()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], changes: ChangesMode.ApplyAutomatically, reads: source);
        var reader = _h.AddSection(["Our plans are cheaper."], LiveSectionMode.Watch, upstream: [section], title: "Compare");
        _h.Ai.Then(Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));

        await _h.RunAsync(section);

        var request = _h.Collab.Patches.Single().Request;
        request.Mode.Should().Be(CollabPatchMode.Direct);
        request.MaxDeletionShare.Should().Be(0.4, "LiveSections:AutoDeleteThreshold, for the collab service's own measure");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be(NewTable);
        var suggestion = _h.SuggestionsOf(section).Should().ContainSingle().Subject;
        suggestion.Id.Should().Be(request.SuggestionId, "the versions recorded around it carry its id");
        suggestion.Status.Should().Be(SuggestionStatus.Accepted);
        suggestion.ResolvedByUserId.Should().BeNull("it was applied automatically");
        suggestion.Edits.Single().Status.Should().Be(SuggestionEditStatus.Accepted);
        _h.LastRun(section).SuggestionId.Should().Be(suggestion.Id);
        section.State.Should().Be(LiveSectionState.UpToDate);
        _h.Notifications.Notifications.Should().BeEmpty("nothing waits for review");
        var (_, post) = _h.Channels.Posts.Should().ContainSingle("the project's channel hears of a direct update").Subject;
        (post.Event, post.Detail).Should().Be((SectionEvents.Updated, "Starter rose."));
        post.Url.Should().EndWith($"/d/{section.DocumentId}?section={section.Id}");

        reader.InputsChangedAt.Should().NotBeNull("an applied change reaches the sections that read this one");
        reader.InputsChangedBy.Should().Be(TriggerType.UpstreamChange);
    }

    [Fact]
    public async Task AnUpstreamChange_IsPassedOnOneHopFurther_AndStopsAtTheDepthCap()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], changes: ChangesMode.ApplyAutomatically, reads: source);
        var reader = _h.AddSection(["Our plans are cheaper."], LiveSectionMode.Watch, upstream: [section], title: "Compare");
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));

        // This run is for a change that came through three sections already.
        section.MarkInputsChanged(TriggerType.UpstreamChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero, depth: 3);
        await _h.RunAsync(section, TriggerType.UpstreamChange);

        reader.InputsChangedBy.Should().Be(TriggerType.UpstreamChange);
        reader.UpstreamDepth.Should().Be(4);

        // At the cap, the change goes no further (a cycle can't loop).
        _h.Collab.Seed(section.DocumentId, ["# Competitor brief", $"[section:{section.Id}]", Table, "[/section]"]);
        _h.ChangeSource(source, Raised + " Billed monthly.");
        var capped = _h.AddSection(["Our plans are cheaper."], LiveSectionMode.Watch, upstream: [section], title: "Compare again");
        reader.TakePendingInputs();
        section.MarkInputsChanged(TriggerType.UpstreamChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero, depth: LiveSection.MaxUpstreamDepth);
        await _h.RunAsync(section, TriggerType.UpstreamChange);

        _h.Collab.Patches.Should().HaveCount(2, "the section itself still ran");
        reader.InputsChangedAt.Should().BeNull();
        capped.InputsChangedAt.Should().BeNull();
    }

    [Fact]
    public async Task InAutomaticMode_FlaggedEditsBecomeSuggestions_AndDroppedOnesAreSkipped()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Starter is $12.", "Pro is $30.", "Teams can ask for a quote."],
            changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section);
        var outside = _h.Collab.BlockIds(section.DocumentId)[0]; // the heading above the section
        _h.Ai.Then(Patch("Prices changed.",
            Replace(blocks[0], "Starter is $15.", "Starter costs $15 per month"),         // Ok: applied directly
            Replace(blocks[1], "Pro is $35.", "Pro costs $30 per month"),                 // Flagged: $35 isn't supported
            Replace(blocks[2], "Teams can ask for a quote, from $99.", "This quote is nowhere"), // Flagged: citation not found
            Replace(outside, "# Hacked", "Starter costs $15 per month")));                // Dropped: outside the section

        await _h.RunAsync(section);

        var patches = _h.Collab.Patches.Select(p => p.Request).ToList();
        patches.Select(p => p.Mode).Should().Equal(CollabPatchMode.Direct, CollabPatchMode.Suggest);
        patches[0].Edits.Select(e => e.Block).Should().Equal(blocks[0]);
        patches[1].Edits.Select(e => e.Block).Should().Equal(blocks[1], blocks[2]);
        patches.SelectMany(p => p.Edits).Should().NotContain(e => e.Block == outside);

        var waiting = _h.SuggestionsOf(section).Single(s => s.IsPending);
        waiting.Edits.Select(e => (e.Verdict, string.Join(",", e.Reasons))).Should().Equal(
            (SuggestionEditVerdict.Flagged, "UnsupportedNumber"),
            (SuggestionEditVerdict.Flagged, "CitationNotFound,UnsupportedNumber"));
        _h.SuggestionsOf(section).Single(s => !s.IsPending).Status.Should().Be(SuggestionStatus.Accepted);
        _h.LastRun(section).SuggestionId.Should().Be(waiting.Id, "the run points at what waits for review");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().StartWith("Starter is $15.");
        section.State.Should().Be(LiveSectionState.ChangesWaiting);
    }

    [Fact]
    public async Task ALargeDeletion_TurnsTheWholeAutomaticPatchIntoSuggestions()
    {
        var source = _h.AddSource("Only Starter is left: Starter costs $12 per month.");
        var section = _h.AddSection(["Starter is $12 a month for small teams.", "Pro is $30 a month with priority support.",
            "Scale is $60 a month with single sign-on."], changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section);
        _h.Ai.Then(Patch("Pro and Scale are gone.",
            Delete(blocks[1], "Only Starter is left"),
            Delete(blocks[2], "Only Starter is left")));

        await _h.RunAsync(section);

        _h.Collab.Patches.Single().Request.Mode.Should().Be(CollabPatchMode.Suggest);
        _h.SuggestionsOf(section).Single().Edits.Should().OnlyContain(e => e.Status == SuggestionEditStatus.Pending)
            .And.OnlyContain(e => e.Verdict == SuggestionEditVerdict.Flagged && e.Reasons.SequenceEqual(new[] { "LargeDeletion" }),
                "each edit says why it waits for review");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Split('\n').Should().HaveCount(3, "nothing was deleted");
    }

    [Fact]
    public async Task ALargeDeletionTheCollabServiceFinds_IsSentAgainAsOneSuggestion_UnderTheSameId()
    {
        // The validator's estimate (0.4) lets the patch through; the collab service, measuring it on the document with
        // the threshold the patch carries, finds it removes more, as it would for words the estimate missed hiding.
        _h.Options.AutoDeleteThreshold = 0.1;
        var source = _h.AddSource("Starter is $12 a month.");
        var section = _h.AddSection(["Starter is $12 a month for small teams.", "Pro is $30 a month with priority support.",
            "Scale is $60 a month with single sign-on."], changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section);
        var before = _h.Collab.MarkdownOf(section.DocumentId, section.Id);
        _h.Ai.Then(Patch("Starter is for everyone.",
            Replace(blocks[0], "Starter is $12 a month.", "Starter is $12 a month"),                       // Ok: applied directly
            Replace(blocks[1], "Pro is $35 a month with priority support.", "This quote is nowhere")));  // Flagged

        await _h.RunAsync(section);

        var patches = _h.Collab.Patches.Select(p => p.Request).ToList();
        patches.Select(p => p.Mode).Should().Equal(CollabPatchMode.Direct, CollabPatchMode.Suggest);
        patches[0].MaxDeletionShare.Should().Be(0.1, "the direct patch carries LiveSections:AutoDeleteThreshold");
        patches[1].MaxDeletionShare.Should().BeNull();
        patches[1].SuggestionId.Should().Be(patches[0].SuggestionId, "nothing of the refused patch was stored, so its id is sent again");
        patches[1].Edits.Select(e => e.Block).Should().Equal(blocks[0], blocks[1]);
        patches[1].SupersedeIds.Should().BeEmpty();

        var suggestion = _h.SuggestionsOf(section).Should().ContainSingle().Subject;
        suggestion.Id.Should().Be(patches[0].SuggestionId);
        (suggestion.Status, suggestion.Direct).Should().Be((SuggestionStatus.Pending, false));
        suggestion.Edits.Select(e => (e.Position, e.Block, e.Verdict, string.Join(",", e.Reasons), e.Status)).Should().Equal(
            (0, blocks[0], SuggestionEditVerdict.Flagged, "LargeDeletion", SuggestionEditStatus.Pending),
            (1, blocks[1], SuggestionEditVerdict.Flagged, "CitationNotFound,UnsupportedNumber,LargeDeletion", SuggestionEditStatus.Pending));
        suggestion.Blocks.Should().Contain([blocks[0], blocks[1]]);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Be(before, "nothing was applied directly");
        _h.LastRun(section).SuggestionId.Should().Be(suggestion.Id);
        section.State.Should().Be(LiveSectionState.ChangesWaiting);
        _h.Notifications.Notifications.Should().ContainSingle().Which.Kind.Should().Be(NotificationKind.ChangesWaiting);
    }

    [Fact]
    public async Task ABlockAPersonEditedDuringTheRun_IsSuggestedNotOverwritten()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Starter is $12.", "Pro is $30."], changes: ChangesMode.ApplyAutomatically, reads: source);
        var blocks = _h.Blocks(section);
        _h.Ai.Then(Patch("Starter rose.", Replace(blocks[0], "Starter is $15.", "Starter costs $15 per month")));
        var edited = false;
        _h.Collab.BeforePatch = documentId =>
        {
            if (edited)
                return;
            edited = true;
            _h.Collab.Edit(documentId, blocks[0], "Starter is $12 (per seat).");
        };

        await _h.RunAsync(section);

        var patches = _h.Collab.Patches.Select(p => p.Request).ToList();
        patches.Select(p => p.Mode).Should().Equal(CollabPatchMode.Direct, CollabPatchMode.Suggest);
        patches[1].Edits.Single().BaseHash.Should().Be(LiveCollabClient.Hash("Starter is $12 (per seat)."), "it is suggested against the person's text");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().StartWith("Starter is $12 (per seat).");
        var waiting = _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending).Subject;
        waiting.Edits.Single().Status.Should().Be(SuggestionEditStatus.Pending);
        _h.SuggestionsOf(section).Should().HaveCount(1, "the direct attempt applied nothing, so it isn't kept");
    }

    [Fact]
    public async Task ANewerRun_SupersedesTheSectionsOlderPendingSuggestion()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        var block = _h.Blocks(section)[0];
        _h.Ai.Then(Patch("Starter rose.", Replace(block, NewTable, "Starter costs $12 per month")));
        await _h.RunAsync(section);
        var first = _h.SuggestionsOf(section).Single();

        _h.ChangeSource(source, "Starter costs $19 per month.\nPro costs $30 per month.");
        _h.Ai.Then(Patch("Starter rose again.", Replace(block, NewTable.Replace("$15", "$19"), "Starter costs $19 per month")));
        await _h.RunAsync(section);

        first.Status.Should().Be(SuggestionStatus.Superseded);
        first.Edits.Single().Status.Should().Be(SuggestionEditStatus.Rejected);
        var second = _h.SuggestionsOf(section).Single(s => s.IsPending);
        second.Summary.Should().Be("Starter rose again.");
        _h.Collab.ProjectionOf(section.DocumentId).Suggestions.Select(s => s.Id).Should().Equal(second.Id);
        section.PendingSuggestions.Should().Be(1);
    }

    [Fact]
    public async Task WhenPeopleChangedEveryBlock_TheRunIsQueuedAgainOnce_ThenFails()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Starter is $12."], reads: source);
        var block = _h.Blocks(section)[0];
        section.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], "Starter is $15.", "Starter costs $15 per month")));
        var edits = 0;
        _h.Collab.BeforePatch = documentId => _h.Collab.Edit(documentId, block, $"Starter is $12 (edit {++edits}).");

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Queued, "the job runs again to read the new text");
        job.AttemptCount.Should().Be(1);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Failed);
        section.State.Should().NotBe(LiveSectionState.Failing, "a retry follows");
        section.InputsChangedAt.Should().NotBeNull("the change waits for the retry");
        _h.Store.Suggestions.Should().BeEmpty("a suggestion that reached nothing isn't kept");

        _h.MakeDue(job);
        await _h.ProcessAsync();

        job.Status.Should().Be(UpdateJobStatus.Done, "the second conflict isn't retried");
        job.Phase.Should().Be(Arxtic.Application.Pipeline.JobPhases.Failed, "the stream says failed");
        _h.Ai.SectionCalls.Should().Be(2);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Failed);
        section.State.Should().Be(LiveSectionState.Failing);
        _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SectionFailing && n.UserId == _h.Owner.Id);
    }

    [Fact]
    public async Task APatchTheCollabServiceAppliedButDidntStore_IsSentAgainWithTheSameId()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $12 per month")));
        _h.Collab.AppliedButUnstoredNext = true;

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Done);
        _h.Collab.Patches.Select(p => p.Request.SuggestionId).Distinct().Should().ContainSingle("the retry reuses the suggestion id");
        _h.Collab.Patches.Should().HaveCount(2);
        var suggestion = _h.SuggestionsOf(section).Should().ContainSingle().Subject;
        suggestion.Status.Should().Be(SuggestionStatus.Pending, "409 already-applied means it went in");
        _h.Ai.SectionCalls.Should().Be(1);
    }

    [Fact]
    public async Task AfterAlreadyApplied_TheDocumentSaysWhatWentIn_AndWhatWasSuperseded()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Starter is $12.", "Pro is $30."], reads: source);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], "Starter is $15.", "Starter costs $15 per month")));
        await _h.RunAsync(section);
        var older = _h.SuggestionsOf(section).Single();

        // A newer run whose answer is lost after it went in: the resent patch is 409 already-applied.
        _h.ChangeSource(source, Raised + " Billed monthly.");
        _h.Ai.Then(_ => Patch("Starter rose again.", Replace(_h.Blocks(section)[0], "Starter is $15 a month.", "Starter costs $15 per month")));
        _h.Collab.AppliedButUnstoredNext = true;
        await _h.RunAsync(section);

        var newer = _h.SuggestionsOf(section).Single(s => s.Id != older.Id);
        newer.Status.Should().Be(SuggestionStatus.Pending);
        newer.Edits.Single().Status.Should().Be(SuggestionEditStatus.Pending, "the document holds it");
        older.Status.Should().Be(SuggestionStatus.Superseded, "the document no longer holds the older one");
        section.PendingSuggestions.Should().Be(1);
    }

    [Fact]
    public async Task AfterAlreadyApplied_ADirectEditThatConflicted_IsntRecordedAsApplied()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Starter is $12.", "Pro is $30."], changes: ChangesMode.ApplyAutomatically, reads: source);
        var (starter, pro) = (_h.Blocks(section)[0], _h.Blocks(section)[1]);
        _h.Ai.Then(_ => Patch("Prices rose.",
            Replace(starter, "Starter is $15.", "Starter costs $15 per month"),
            Replace(pro, "Pro is $30 per month.", "Pro costs $30 per month")));
        // A person edits the Pro line while the model writes; the answer to the patch is then lost.
        _h.Collab.BeforePatch = documentId => { _h.Collab.Edit(documentId, pro, "Pro is $30 (our note)."); _h.Collab.BeforePatch = null; };
        _h.Collab.AppliedButUnstoredNext = true;

        await _h.RunAsync(section);

        var applied = _h.SuggestionsOf(section).Single(s => s.Direct);
        applied.Edits.Select(e => e.Status).Should().Equal(SuggestionEditStatus.Accepted, SuggestionEditStatus.Conflict);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Should().Contain("Starter is $15.").And.Contain("Pro is $30 (our note).");
    }

    [Fact]
    public async Task AFailingRun_IsRetried_ThenTheSectionIsFailing_AndPeopleAreTold()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(new HttpRequestException("The provider answered 500."));

        var job = await _h.RunAsync(section);
        for (var i = 0; i < 2; i++)
        {
            _h.MakeDue(job);
            await _h.ProcessAsync();
        }

        job.Status.Should().Be(UpdateJobStatus.Failed);
        job.AttemptCount.Should().Be(3);
        _h.Runs.Runs.Where(r => r.SectionId == section.Id).Should().HaveCount(3).And.OnlyContain(r => r.Status == SectionRunStatus.Failed);
        section.State.Should().Be(LiveSectionState.Failing);
        section.LastError.Should().Be("The AI provider couldn't be reached or returned an error.");
        section.InputsChangedAt.Should().BeNull("after the last attempt the change isn't retried by the sweep");
        _h.Notifications.Notifications.Should().ContainSingle(n => n.Kind == NotificationKind.SectionFailing);
        _h.Channels.Posts.Should().ContainSingle().Which.Message.Event.Should().Be(SectionEvents.Failing);
        _h.Usage.Committed.Should().BeEmpty("no tokens were used");
        _h.Usage.Released.Should().HaveCount(3, "each attempt's reservation is given back");
    }

    [Fact]
    public async Task ALongSource_IsDigestedFirst_AndBothModelCallsAreMetered()
    {
        _h.Options.SourceTokenBudget = Arxtic.Application.LiveSections.LiveSectionsOptionsValidator.MinSourceTokenBudget;
        var filler = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Footer link {i} to somewhere else on the site."));
        var source = _h.AddSource("Starter costs $15 per month.\n" + filler);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(request => request.Name == Arxtic.Application.Ai.Sections.BlockPatchSchema.Name
            ? Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month"))
            : new { excerpts = "Starter costs $15 per month." });

        await _h.RunAsync(section);

        _h.Ai.Requests.Select(r => r.Name).Should().Equal("source_excerpts", Arxtic.Application.Ai.Sections.BlockPatchSchema.Name);
        _h.Ai.Requests[1].Prompt.Should().Contain("Starter costs $15 per month.").And.NotContain("Footer link 99", "the run reads the excerpts");
        _h.Usage.Committed.Single().Quantity.Should().Be(2 * 1200, "the digest's tokens are part of the run");
        var run = _h.LastRun(section);
        (run.PromptTokens, run.OutputTokens).Should().Be((2000L, 400L));
        _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending);
    }

    [Fact]
    public async Task AFailedRun_CostsNothing_AndKeepsItsTokensInTheHistory()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(new AiAnswerException("not a patch", new AiUsage(900, 0, 100)));

        await _h.RunAsync(section);

        _h.LastRun(section).Error.Should().Be("The model's answer wasn't a valid patch.");
        Assert.Equal((900L, 100L), (_h.LastRun(section).PromptTokens, _h.LastRun(section).OutputTokens));

        _h.Ai.Then(new AiAnswerException("repair failed", new AiUsage(700, 0, 50), inner: new HttpRequestException("500")));
        var retried = _h.Jobs.Jobs.Single();
        _h.MakeDue(retried);
        await _h.ProcessAsync();
        Assert.Empty(_h.Usage.Committed);
        Assert.Equal(2, _h.Usage.Released.Count);
    }

    [Fact]
    public async Task AFailedModelCall_AndItsRetry_CountAgainstTheRateLimit()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(new AiAnswerException("down", new AiUsage(700, 0, 50), inner: new HttpRequestException("500")));

        await _h.RunAsync(section);

        _h.RateLimit.Count(null, section.Id).Should().Be(1, "the attempt reserved usage, so it counts though the call failed");
        _h.Ai.Then(new AiAnswerException("down", null, inner: new HttpRequestException("500")));
        _h.MakeDue(_h.Jobs.Jobs.Single());
        await _h.ProcessAsync();
        _h.RateLimit.Count(null, section.Id).Should().Be(2, "each retry counts");
    }

    [Fact]
    public async Task AtTheWorkspacesDailyCap_RunsInEverySection_AreSkipped_AndKeepTheirChange()
    {
        _h.Options.MaxModelCallsPerWorkspacePerDay = 2;
        var source = _h.AddSource(Raised);
        var first = _h.AddSection([Table], reads: source);
        var second = _h.AddSection([Table], reads: source);
        var third = _h.AddSection([Table], reads: source);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(first)[0], NewTable, "Starter costs $15 per month")));
        await _h.RunAsync(first);
        // A failed call is free, but it counts.
        _h.Ai.Then(new AiAnswerException("down", new AiUsage(700, 0, 50), inner: new HttpRequestException("500")));
        await _h.RunAsync(second);
        _h.ModelCalls.Calls.Values.Should().Equal(2);
        _h.Usage.Committed.Should().ContainSingle("the failed call is free");
        var calls = _h.Ai.Requests.Count;

        third.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);
        var job = await _h.RunAsync(third);

        job.Status.Should().Be(UpdateJobStatus.Done);
        job.Phase.Should().Be("skipped");
        _h.LastRun(third).Status.Should().Be(SectionRunStatus.Skipped);
        _h.LastRun(third).Error.Should().StartWith("This workspace's live sections have called the AI model 2 times today");
        third.State.Should().NotBe(LiveSectionState.Failing);
        third.LastError.Should().BeNull();
        third.InputsChangedBy.Should().Be(TriggerType.SourceChange, "its change waits for tomorrow");
        _h.Ai.Requests.Should().HaveCount(calls, "no model call");
        _h.Notifications.Notifications.Should().NotContain(n => n.SectionId == third.Id);

        // The retry of the failed run is held back by the cap too, and never fails.
        _h.MakeDue(_h.Jobs.Jobs.Single(j => j.TargetId == second.Id));
        await _h.ProcessAsync();
        _h.LastRun(second).Status.Should().Be(SectionRunStatus.Skipped);
        second.State.Should().NotBe(LiveSectionState.Failing);
        second.InputsChangedAt.Should().NotBeNull("its change waits too");
    }

    [Fact]
    public async Task AnotherWorkerUsesTheLastCallWhileReserving_TheRunWaitsAndReleasesItsHold()
    {
        _h.Options.MaxModelCallsPerWorkspacePerDay = 1;
        var section = _h.AddSection([Table], reads: _h.AddSource(Raised));
        section.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);
        _h.Usage.OnReserve = () =>
            _h.ModelCalls.Calls[(_h.Workspace.Id, ModelCaller.LiveSections, DateOnly.FromDateTime(DateTime.UtcNow))] = 1;

        await _h.RunAsync(section);

        _h.ModelCalls.Calls.Values.Should().Equal(1);
        _h.Ai.Requests.Should().BeEmpty();
        _h.Usage.Released.Should().ContainSingle();
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Skipped);
        section.InputsChangedBy.Should().Be(TriggerType.SourceChange);
    }

    [Fact]
    public async Task AFirstModelCallThatFailsWithoutUsage_StillCountsTowardTheDailyCap()
    {
        _h.Options.MaxModelCallsPerWorkspacePerDay = 1;
        var source = _h.AddSource(Raised);
        var first = _h.AddSection([Table], reads: source);
        var second = _h.AddSection([Table], reads: source);
        // The provider can't be reached.
        _h.Ai.Then(new HttpRequestException("Connection refused"));

        await _h.RunAsync(first);

        _h.Usage.Committed.Should().BeEmpty("the hold was given back");
        _h.ModelCalls.Calls.Values.Should().Equal(1);
        second.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);
        await _h.RunAsync(second);
        _h.LastRun(second).Status.Should().Be(SectionRunStatus.Skipped, "the failed attempt used up the day's one call");
        _h.Ai.Requests.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task WithNoDailyCap_OrUnlimitedUsage_ModelRunsGoOn(int cap, bool unlimited)
    {
        _h.Options.MaxModelCallsPerWorkspacePerDay = cap;
        for (var call = 0; call < 3; call++)
            await _h.ModelCalls.AddAsync(_h.Workspace.Id, ModelCaller.LiveSections, DateOnly.FromDateTime(DateTime.UtcNow), default);
        var section = _h.AddSection([Table], reads: _h.AddSource(Raised));
        if (unlimited)
        {
            TestWorkspaces.SetPlan(_h.Workspace, TestWorkspaces.UnlimitedUsage);
            // Nor does this section have a limit of its own.
            for (var run = 0; run < 50; run++)
                await _h.RateLimit.IncrementAsync(null, section.Id);
        }
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));

        await _h.RunAsync(section);

        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Succeeded);
    }

    [Fact]
    public async Task AWorkspaceWithoutAi_SkipsTheRun_KeepsItsChange_AndRunsItOnceThePlanHasAi()
    {
        TestWorkspaces.SetPlan(_h.Workspace, TestWorkspaces.NoFeatures);
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], reads: source);
        section.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Done);
        job.Phase.Should().Be("skipped");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Skipped);
        _h.LastRun(section).Error.Should().Be("AI generation isn't included in this workspace's plan.");
        section.State.Should().NotBe(LiveSectionState.Failing);
        section.LastError.Should().BeNull();
        section.InputsChangedBy.Should().Be(TriggerType.SourceChange, "its change waits for AI");
        _h.Notifications.Notifications.Should().BeEmpty("no Update failed notification");
        _h.Ai.Requests.Should().BeEmpty();

        // The plan gains ai: the change runs.
        TestWorkspaces.SetPlan(_h.Workspace, TestWorkspaces.Everything);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));
        section.TakePendingInputs();
        await _h.RunAsync(section);
        _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending);
    }

    [Fact]
    public async Task BlocksSharingAnId_SkipTheRunBeforeAnyModelCall_KeepingItsChange_UntilTheyAreRepaired()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection(["Our prices:", Table], reads: source);
        var blocks = _h.Blocks(section);
        _h.Collab.ShareBlockId(section.DocumentId, blocks[1], blocks[0]);
        section.MarkInputsChanged(TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero);

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Done);
        job.Phase.Should().Be("skipped");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Skipped);
        _h.LastRun(section).Error.Should().Contain("being repaired");
        section.InputsChangedBy.Should().Be(TriggerType.SourceChange, "its change waits for the repair");
        section.State.Should().NotBe(LiveSectionState.Failing);
        _h.Ai.Requests.Should().BeEmpty("no model call is made for blocks an edit can't tell apart");
        _h.Usage.Committed.Should().BeEmpty();
        _h.Notifications.Notifications.Should().BeEmpty();

        // The collab service repairs the IDs on its next store: the change runs.
        _h.Collab.RepairBlockIds(section.DocumentId);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[1], NewTable, "Starter costs $15 per month")));
        section.TakePendingInputs();
        await _h.RunAsync(section);
        _h.SuggestionsOf(section).Should().ContainSingle(s => s.IsPending);
    }

    [Fact]
    public async Task AWatchSection_WithBlocksSharingAnId_StillGoesStale()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection(["Our prices:", Table], LiveSectionMode.Watch, instruction: "", reads: source);
        await _h.RunAsync(section, TriggerType.FirstFill);
        var blocks = _h.Blocks(section);
        _h.Collab.ShareBlockId(section.DocumentId, blocks[1], blocks[0]);
        _h.ChangeSource(source, Raised);

        await _h.RunAsync(section, TriggerType.SourceChange);

        section.State.Should().Be(LiveSectionState.Stale, "Watch never edits, so it doesn't wait for the repair");
    }

    [Fact]
    public async Task WithAiOff_ARunThatNeedsTheModelIsSkipped_AndKeepsItsChange()
    {
        _h.AiOptions.Provider = AiProvider.None;
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);

        var job = await _h.RunAsync(section, TriggerType.FirstFill, _h.Owner.Id);

        job.Status.Should().Be(UpdateJobStatus.Done);
        job.Phase.Should().Be("skipped");
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Skipped);
        _h.LastRun(section).Error.Should().Be("AI is off on this server.");
        section.State.Should().Be(LiveSectionState.UpdateDue);
        (section.InputsChangedBy, section.InputsChangedByUserId).Should().Be((TriggerType.FirstFill, (Guid?)_h.Owner.Id),
            "a first fill becomes a pending change, so it runs once AI is on");
    }

    [Fact]
    public async Task ASectionSomeoneChangesDuringBothAttempts_FailsWithoutACharge()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        var typed = 0;
        _h.Collab.BeforePatch = document => _h.Collab.Edit(document, _h.Blocks(section)[0], $"Typed meanwhile {++typed}.");
        for (var attempt = 0; attempt < 2; attempt++)
            _h.Ai.Then(_ => Patch("New prices.", Replace(_h.Blocks(section)[0], "Starter costs $12.", "Starter costs $12 per month")));

        var job = await _h.RunAsync(section);
        _h.MakeDue(job);
        await _h.ProcessAsync();

        typed.Should().Be(2);
        var last = _h.LastRun(section);
        last.Status.Should().Be(SectionRunStatus.Failed);
        last.Error.Should().StartWith("The section changed while it was updated, twice");
        _h.Usage.Committed.Should().BeEmpty("nothing it wrote was used");
        _h.Usage.Released.Should().HaveCount(2);
    }

    [Fact]
    public async Task ABusySourceCheck_PostponesTheRun_LeavingNoTrace()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        _h.Checker.Always(id => new SourceCheckResult(id, null, SourceCheckOutcome.Busy, null, [], "Every extraction slot is taken."));

        var job = await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id);

        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.AttemptCount.Should().Be(0);
        job.ScheduledFor.Should().BeAfter(DateTime.UtcNow.AddSeconds(30));
        _h.Runs.Runs.Should().BeEmpty();
        section.State.Should().Be(LiveSectionState.UpToDate);
        _h.Ai.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateNow_ChecksTheSourcesFirst_AndASectionTheEditorHasntInsertedWaits()
    {
        var document = _h.AddDocument();
        var source = _h.AddSource(Pricing);
        var section = new LiveSection(document.Id, _h.Workspace.Id, "Pricing", "Prices", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Top, _h.Owner.Id, DateTime.UtcNow, placedAt: null);
        section.SetInputs([new(SectionInputKind.Source, source.Id)], DateTime.UtcNow);
        _h.Store.Sections.Add(section);
        _h.Collab.Seed(document.Id, "Intro");

        var job = await _h.RunAsync(section, TriggerType.FirstFill, _h.Owner.Id);

        job.Status.Should().Be(UpdateJobStatus.Queued, "the node hasn't arrived");
        _h.Runs.Runs.Should().BeEmpty();

        _h.Collab.Seed(document.Id, "Intro", $"[section:{section.Id}]", "_Arxtic fills this in._", "[/section]");
        _h.Ai.Then(_ => Patch("Filled in.", Replace(_h.Blocks(section)[0], Table, "Starter costs $12 per month", "Pro costs $30 per month")));
        _h.MakeDue(job);
        await _h.ProcessAsync();

        job.Status.Should().Be(UpdateJobStatus.Done);
        section.PlacedAt.Should().NotBeNull();
        _h.Checker.Checks.Should().BeEmpty("a first fill checks only sources without content");
        _h.SuggestionsOf(section).Should().ContainSingle();

        await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id);
        _h.Checker.Checks.Should().Equal((source.Id, SourceCheckReason.Manual));
    }

    [Fact]
    public async Task ADetachedOrDuplicatedSection_IsSkipped()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        section.Detach(DateTime.UtcNow);

        await _h.RunAsync(section);

        _h.LastRun(section).Status.Should().Be(SectionRunStatus.Skipped);
        _h.LastRun(section).Error.Should().Be("The section is no longer in its document.");
        _h.Ai.Requests.Should().BeEmpty();
    }
    // ---- Metering, entries past the cap, and runs that stop partway ----

    [Fact]
    public async Task ADigestCallThatFails_IsReservedFirst_AndCostsNothing()
    {
        _h.Options.SourceTokenBudget = Arxtic.Application.LiveSections.LiveSectionsOptionsValidator.MinSourceTokenBudget;
        var source = _h.AddSource(LongText("Starter costs $15 per month."));
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(request => request.Name == "source_excerpts"
            ? new HttpRequestException("500")
            : Patch("Unused.", Replace(_h.Blocks(section)[0], NewTable)));

        await _h.RunAsync(section);

        _h.Usage.Reserved.Should().ContainSingle("the run reserves before the digest calls the model");
        Assert.Empty(_h.Usage.Committed);
        _h.Ai.SectionCalls.Should().Be(0);
    }

    [Fact]
    public async Task ALaterSourcesDigestFailing_ChargesNothingForTheEarlierOnes()
    {
        _h.Options.SourceTokenBudget = Arxtic.Application.LiveSections.LiveSectionsOptionsValidator.MinSourceTokenBudget;
        var first = _h.AddSource(LongText("Starter costs $15 per month."), "Pricing page");
        var second = _h.AddSource(LongText("Pro costs $40 per month."), "Pro page");
        var section = _h.AddSection([Table], reads: [first, second]);
        var digests = 0;
        _h.Ai.Then(request => request.Name == "source_excerpts"
            ? ++digests == 1 ? new { excerpts = "Starter costs $15 per month." } : new HttpRequestException("provider down")
            : Patch("Unused.", Replace(_h.Blocks(section)[0], NewTable)));

        await _h.RunAsync(section);

        Assert.Empty(_h.Usage.Committed);
        Assert.Single(_h.Usage.Released);
    }

    [Fact]
    public async Task ARefusedReservation_MeansNoModelCall_NotEvenTheDigest()
    {
        _h.Options.SourceTokenBudget = Arxtic.Application.LiveSections.LiveSectionsOptionsValidator.MinSourceTokenBudget;
        var source = _h.AddSource(LongText("Starter costs $15 per month."));
        var section = _h.AddSection([Table], reads: source);
        _h.Usage.Refuse = true;
        _h.Ai.Then(_ => new { excerpts = "Starter costs $15 per month." });

        var job = await _h.RunAsync(section);

        _h.Ai.Requests.Should().BeEmpty();
        job.Status.Should().Be(UpdateJobStatus.Failed, "over budget doesn't change on retry");
        section.State.Should().Be(LiveSectionState.Failing);
    }

    [Fact]
    public async Task AskFirst_PastTheCap_CarriesItsPendingEntriesForward_AndLosesNone()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        var items = Enumerable.Range(1, 30).Select(i => new SourceItem($"e{i}", $"Entry {i}", $"https://example.com/e{i}",
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var snapshot = _h.ChangeSource(feed, "# Feed\n...", items.Select(i => i.Key).ToList(), items);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();

        await _h.RunAsync(section);

        var first = _h.SuggestionsOf(section).Single();
        Entries(section, SectionItemState.Added).Should().HaveCount(SectionEntries.MaxItemsPerRun).And.OnlyContain(i => i.SuggestionId == first.Id);
        Entries(section, SectionItemState.Pending).Select(i => i.ItemKey).Should().BeEquivalentTo(["e1", "e2", "e3", "e4", "e5"], "the oldest wait");
        section.LastInputsHash.Should().BeNull("entries still wait, so the inputs aren't settled");
        section.InputsChangedAt.Should().NotBeNull("the run brought the waiting count down: one follow-up");

        // The follow-up has nothing newer: it leaves the suggestion as it is, and queues no other.
        section.TakePendingInputs();
        await _h.RunAsync(section);
        first.IsPending.Should().BeTrue();
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
        section.InputsChangedAt.Should().BeNull();

        // Five newer entries: the next run supersedes the first suggestion and carries its entries forward. The
        // newest 25 are written again; the ones that no longer fit wait, Pending. None is lost.
        var newer = Enumerable.Range(31, 5).Select(i => new SourceItem($"e{i}", $"Entry {i}", $"https://example.com/e{i}",
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var later = _h.ChangeSource(feed, "# Feed\n... more", items.Concat(newer).Select(i => i.Key).ToList(), items.Concat(newer).ToList());
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, later.Id, default);
        section.TakePendingInputs();
        await _h.RunAsync(section);

        var second = _h.SuggestionsOf(section).Single(s => s.IsPending);
        first.Status.Should().Be(SuggestionStatus.Superseded);
        Entries(section, SectionItemState.Added).Select(i => i.ItemKey).Should()
            .BeEquivalentTo(Enumerable.Range(11, 25).Select(i => $"e{i}")).And.Subject.Should().HaveCount(25);
        Entries(section, SectionItemState.Added).Should().OnlyContain(i => i.SuggestionId == second.Id);
        Entries(section, SectionItemState.Pending).Select(i => i.ItemKey).Should().BeEquivalentTo(Enumerable.Range(1, 10).Select(i => $"e{i}"));
        Entries(section, SectionItemState.Skipped).Should().BeEmpty();

        // Rejected, its entries are passed over; the five waiting ones go next.
        var caller = new Arxtic.Application.Authorization.WorkspaceCaller(_h.Owner, _h.Workspace, Arxtic.Domain.Workspaces.WorkspaceRole.Owner);
        await _h.Get<Arxtic.Application.LiveSections.Suggestions.SuggestionResolver>().ResolveAsync(caller.User, _h.DocumentOf(section), second, accept: false, blocks: null, default);
        Entries(section, SectionItemState.Skipped).Should().HaveCount(SectionEntries.MaxItemsPerRun);
        await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id);
        _h.Collab.Patches.Last().Request.Edits.Single().Markdown!.Split('\n').Should().HaveCount(10, "the entries that waited go next");
    }

    [Fact]
    public async Task ApplyAutomatically_PastTheCap_QueuesOneFollowUp_ThatWritesTheRest()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: feed);
        var items = Enumerable.Range(1, 30).Select(i => new SourceItem($"e{i}", $"Entry {i}", null,
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var snapshot = _h.ChangeSource(feed, "# Feed\n...", items.Select(i => i.Key).ToList(), items);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();

        await _h.RunAsync(section);

        Entries(section, SectionItemState.Added).Should().HaveCount(SectionEntries.MaxItemsPerRun);
        section.InputsChangedAt.Should().NotBeNull("one follow-up writes the rest");
        section.TakePendingInputs();
        await _h.RunAsync(section);

        Entries(section, SectionItemState.Added).Should().HaveCount(30);
        Entries(section, SectionItemState.Pending).Should().BeEmpty();
        section.InputsChangedAt.Should().BeNull();
        section.LastInputsHash.Should().NotBeNull();
    }

    [Fact]
    public async Task ARunThatStopsAfterItsDirectPatchWentIn_IsReconciled_NotWrittenTwice()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: feed);
        var reader = _h.AddSection(["We track them."], LiveSectionMode.Watch, instruction: "", upstream: [section], title: "Compare");
        var snapshot = _h.ChangeSource(feed, "# Feed\n## One", ["one"], [new SourceItem("one", "One", null, null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();
        // The patch goes in, then the collab service keeps answering 503: the run stops with the patch unrecorded.
        var sends = 0;
        _h.Collab.AppliedButUnstoredNext = true;
        _h.Collab.BeforePatch = _ => { if (++sends > 1) throw new CollabUnavailableException("The collab service answered 503."); };

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Queued, "it is retried");
        var stuck = _h.SuggestionsOf(section).Single();
        stuck.Status.Should().Be(SuggestionStatus.Pending);
        Entries(section, SectionItemState.Added).Should().ContainSingle(i => i.SuggestionId == stuck.Id, "marked with the suggestion, in its first save");

        _h.Collab.BeforePatch = null;
        _h.MakeDue(job);
        await _h.ProcessAsync();

        stuck.Status.Should().Be(SuggestionStatus.Accepted, "the document shows it went in");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Split('\n').Count(l => l == "- One").Should().Be(1);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
        reader.InputsChangedBy.Should().Be(TriggerType.UpstreamChange, "the applied change is passed on");
    }

    [Fact]
    public async Task AStuckRun_RecoveredByTheWorker_NoLongerShowsRunning()
    {
        var source = _h.AddSource(Pricing);
        var section = _h.AddSection([Table], reads: source);
        var job = await _h.Jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, section.Id, TriggerType.SourceChange, DateTime.UtcNow.AddHours(-2)));
        job.Claim("a worker that died");
        typeof(UpdateJob).GetProperty(nameof(UpdateJob.StartedAtUtc))!.SetValue(job, DateTime.UtcNow.AddHours(-1));
        section.StartRun(DateTime.UtcNow.AddHours(-1));
        section.State.Should().Be(LiveSectionState.Running);
        _h.Ai.Then(_ => NoPatch);

        await _h.ProcessAsync();

        section.RunStartedAt.Should().BeNull();
        section.State.Should().NotBe(LiveSectionState.Running);
        job.AttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task ASectionDetachedDuringItsRun_StaysDetached()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([Table], reads: source);
        _h.Ai.Then(_ => Patch("Starter rose.", Replace(_h.Blocks(section)[0], NewTable, "Starter costs $15 per month")));
        // The placement sweep detaches it while the model writes (its node was deleted).
        _h.Collab.BeforePatch = _ => section.Detach(DateTime.UtcNow);

        await _h.RunAsync(section);

        section.Status.Should().Be(LiveSectionStatus.Detached, "a run never re-attaches a section");
    }

    // ---- Add new items: waiting entries and follow-ups ----

    [Fact]
    public async Task ApplyAutomatically_ModelEntriesWrittenWithoutTheirTitle_AreWrittenOnce_WithNoLoop()
    {
        var feed = _h.AddSource("# Releases", "Releases", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- Release 1.0.0: the first release"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically,
            instruction: "One line per release: what it brings.", reads: feed);
        var snapshot = _h.ChangeSource(feed, "# Releases\n## Release 2.0.0\nOffline mode arrives.", ["tag-2"],
            [new SourceItem("tag-2", "Release 2.0.0", "https://example.com/releases/2", null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();
        _h.Ai.Then(_ => Patch("Added the release.", InsertBefore(_h.Blocks(section)[0], "- Offline mode arrives", "Offline mode arrives.")));

        for (var run = 0; run < 4; run++)
        {
            await _h.RunAsync(section);
            section.TakePendingInputs();
        }

        _h.Ai.SectionCalls.Should().Be(1, "the entry counts as written once its patch went in");
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Split('\n').Count(l => l == "- Offline mode arrives").Should().Be(1);
        _h.Store.Items.Single(i => i.ItemKey == "tag-2").State.Should().Be(SectionItemState.Added);
        _h.Usage.Committed.Should().ContainSingle();
    }

    [Fact]
    public async Task AModelThatChangesNothing_LeavesTheEntriesWaiting_WithoutAFollowUp()
    {
        var feed = _h.AddSource("# Releases", "Releases", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- Release 1.0.0"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "One line each.", reads: feed);
        var snapshot = _h.ChangeSource(feed, "# Releases\n## 2.0.0", ["tag-2"], [new SourceItem("tag-2", "Release 2.0.0", null, null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();
        _h.Ai.Then(_ => NoPatch);

        await _h.RunAsync(section);

        _h.Store.Items.Single(i => i.ItemKey == "tag-2").State.Should().Be(SectionItemState.Pending);
        section.InputsChangedAt.Should().BeNull("no patch, no follow-up");
    }

    [Fact]
    public async Task FollowUps_RunWhileTheyBringTheWaitingCountDown_UntilEveryEntryIsWritten()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: feed);
        var items = Enumerable.Range(1, 60).Select(i => new SourceItem($"e{i}", $"Entry {i}", null,
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var snapshot = _h.ChangeSource(feed, "# Feed\n...", items.Select(i => i.Key).ToList(), items);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();

        var written = new List<int>();
        for (var run = 0; run < 5 && (run == 0 || section.InputsChangedAt is not null); run++)
        {
            section.TakePendingInputs();
            await _h.RunAsync(section);
            written.Add(Entries(section, SectionItemState.Added).Count);
        }

        written.Should().Equal([25, 50, 60], "25 + 25 + 10, each follow-up bringing the waiting count down");
        Entries(section, SectionItemState.Pending).Should().BeEmpty();
        section.InputsChangedAt.Should().BeNull("nothing waits");
        section.LastInputsHash.Should().NotBeNull("settled once nothing waits");
    }

    [Fact]
    public async Task AskFirst_ResolvingTheLastSuggestion_RunsTheSectionAgain_ForTheEntriesThatWait()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        var items = Enumerable.Range(1, 30).Select(i => new SourceItem($"e{i}", $"Entry {i}", null,
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var snapshot = _h.ChangeSource(feed, "# Feed\n...", items.Select(i => i.Key).ToList(), items);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();
        await _h.RunAsync(section);
        section.TakePendingInputs(); // its follow-up ran already

        var caller = new Arxtic.Application.Authorization.WorkspaceCaller(_h.Owner, _h.Workspace, Arxtic.Domain.Workspaces.WorkspaceRole.Owner);
        await _h.Get<Arxtic.Application.LiveSections.Suggestions.SuggestionResolver>()
            .ResolveAsync(caller.User, _h.DocumentOf(section), _h.SuggestionsOf(section).Single(), accept: true, blocks: null, default);

        section.InputsChangedAt.Should().NotBeNull("5 entries still wait");
        section.TakePendingInputs();
        await _h.RunAsync(section);
        Entries(section, SectionItemState.Pending).Should().BeEmpty();
    }

    [Fact]
    public async Task ASectionWhoseOnlyBlockIsEmptyAndHoldsASuggestion_StillRuns_AndSupersedesIt()
    {
        var source = _h.AddSource(Raised);
        var section = _h.AddSection([""], reads: source);
        _h.Ai.Then(_ => Patch("Filled in.", Replace(_h.Blocks(section)[0], "Starter is $15.", "Starter costs $15 per month")));
        await _h.RunAsync(section);
        var first = _h.SuggestionsOf(section).Single();
        _h.Collab.ProjectionOf(section.DocumentId).BlocksOf(section.Id).Single().Markdown.Should().BeEmpty("its accepted text is still empty");

        _h.ChangeSource(source, Raised + " Billed monthly.");
        await _h.RunAsync(section);

        _h.LastRun(section).Status.Should().NotBe(SectionRunStatus.Skipped);
        first.Status.Should().Be(SuggestionStatus.Superseded);
    }

    [Fact]
    public async Task AnAddItemsSuggestion_WhoseAnswerWasLost_KeepsItsRecord()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        var snapshot = _h.ChangeSource(feed, "# Feed\n## One", ["one"], [new SourceItem("one", "One", null, null, null)]);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        section.TakePendingInputs();
        _h.Collab.AppliedButUnstoredNext = true;

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Done);
        var suggestion = _h.SuggestionsOf(section).Single();
        suggestion.Status.Should().Be(SuggestionStatus.Pending, "its suggestion is in the document");
        _h.Store.Items.Single(i => i.ItemKey == "one").SuggestionId.Should().Be(suggestion.Id);
        section.State.Should().Be(LiveSectionState.ChangesWaiting);
    }

    // ---- Add new items: many entries, all written ----

    /// <summary>A feed with <paramref name="count"/> entries a check has recorded for <paramref name="section"/>.</summary>
    private async Task<IReadOnlyList<SourceItem>> FeedEntriesAsync(Source feed, int count)
    {
        var items = Enumerable.Range(1, count).Select(i => new SourceItem($"e{i}", $"Entry {i}", null,
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddHours(i), null)).ToList();
        var snapshot = _h.ChangeSource(feed, "# Feed\n...", items.Select(i => i.Key).ToList(), items);
        await _h.Get<Arxtic.Application.LiveSections.SectionChanges>().SourceCheckedAsync(feed.Id, snapshot.Id, default);
        return items;
    }

    private async Task AcceptPendingAsync(LiveSection section)
    {
        var caller = new Arxtic.Application.Authorization.WorkspaceCaller(_h.Owner, _h.Workspace, Arxtic.Domain.Workspaces.WorkspaceRole.Owner);
        await _h.Get<Arxtic.Application.LiveSections.Suggestions.SuggestionResolver>()
            .ResolveAsync(caller.User, _h.DocumentOf(section), _h.SuggestionsOf(section).Single(s => s.IsPending), accept: true, blocks: null, default);
    }

    /// <summary>Runs the section for its pending change while it has one (its follow-ups), at most <paramref name="max"/> times.</summary>
    private async Task RunWhilePendingAsync(LiveSection section, int max = 5)
    {
        for (var i = 0; i < max && section.InputsChangedAt is not null; i++)
        {
            section.TakePendingInputs();
            await _h.RunAsync(section);
        }
    }

    [Fact]
    public async Task AskFirst_30Entries_TheFiveLeftAreWrittenAfterTheAccept()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        await FeedEntriesAsync(feed, 30);

        await RunWhilePendingAsync(section); // the run and its follow-up

        Entries(section, SectionItemState.Added).Should().HaveCount(25);
        Entries(section, SectionItemState.Pending).Should().HaveCount(5);
        section.LastInputsHash.Should().BeNull("entries wait, whatever the outcome (the follow-up ended NoChange)");
        section.InputsChangedAt.Should().BeNull("a run that only carried its suggestion queues no follow-up");

        await AcceptPendingAsync(section);
        await RunWhilePendingAsync(section);

        Entries(section, SectionItemState.Added).Should().HaveCount(30);
        Entries(section, SectionItemState.Pending).Should().BeEmpty();
        _h.SuggestionsOf(section).Single(s => s.IsPending).Edits.Single().Markdown!.Split('\n').Should().HaveCount(5);

        // Update now works too, until nothing waits.
        await AcceptPendingAsync(section);
        await _h.RunAsync(section, TriggerType.Manual, _h.Owner.Id);
        _h.LastRun(section).Status.Should().Be(SectionRunStatus.NoChange);
    }

    [Fact]
    public async Task AskFirst_60Entries_AreAllWrittenAcrossTwoAccepts()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, instruction: "", reads: feed);
        await FeedEntriesAsync(feed, 60);

        await RunWhilePendingAsync(section);
        await AcceptPendingAsync(section);
        await RunWhilePendingAsync(section);
        Entries(section, SectionItemState.Added).Should().HaveCount(50);
        await AcceptPendingAsync(section);
        await RunWhilePendingAsync(section);

        Entries(section, SectionItemState.Added).Should().HaveCount(60);
        Entries(section, SectionItemState.Pending).Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyAutomatically_AFirstAttemptCollabRefuses_ThenTheRetry_WritesAll30()
    {
        var feed = _h.AddSource("# Feed", "Feed", Arxtic.Domain.Sources.ConnectorType.Rss);
        var section = _h.AddSection(["- First"], LiveSectionMode.AddItems, changes: ChangesMode.ApplyAutomatically, instruction: "", reads: feed);
        await FeedEntriesAsync(feed, 30);
        section.TakePendingInputs();
        _h.Collab.FailNext["Patch"] = new CollabRequestException(CollabErrorKind.Conflict, 409, "The document changed.");

        var job = await _h.RunAsync(section);

        job.Status.Should().Be(UpdateJobStatus.Queued, "retried");
        Entries(section, SectionItemState.Pending).Should().HaveCount(30, "nothing went in, so nothing was used up");
        _h.MakeDue(job);
        await _h.ProcessAsync();
        await RunWhilePendingAsync(section);

        Entries(section, SectionItemState.Added).Should().HaveCount(30);
        _h.Collab.MarkdownOf(section.DocumentId, section.Id).Split('\n').Count(l => l.StartsWith("- Entry", StringComparison.Ordinal)).Should().Be(30);
    }

    private static string LongText(string first) =>
        first + "\n" + string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Footer link {i} to somewhere else on the site."));

    private IReadOnlyList<LiveSectionItem> Entries(LiveSection section, SectionItemState state) =>
        _h.Store.Items.Where(i => i.SectionId == section.Id && i.State == state).ToList();
}
