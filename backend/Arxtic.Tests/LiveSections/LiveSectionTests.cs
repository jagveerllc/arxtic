using Arxtic.Application.LiveSections;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>The section aggregate: status from pause and placement, state from runs and suggestions, inputs, pending changes.</summary>
public class LiveSectionTests
{
    private static readonly DateTime Now = new(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ReattachingAtTheLimit_BringsTheSectionBackPaused()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        section.Detach(Now);

        section.MarkPlaced(Now, paused: true);

        section.Status.Should().Be(LiveSectionStatus.Paused);
        section.DetachedAt.Should().BeNull();
    }

    [Fact]
    public void Detaching_KeepsAPause_ForWhenTheSectionComesBack()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        section.Pause(Now);
        section.Detach(Now);
        section.Status.Should().Be(LiveSectionStatus.Detached);

        section.MarkPlaced(Now);
        section.Status.Should().Be(LiveSectionStatus.Paused);
        section.Resume(Now);
        section.Status.Should().Be(LiveSectionStatus.Active);
        section.IsActive.Should().BeTrue();
    }

    [Fact]
    public void State_PrefersRunningThenFailingThenWaitingThenStale()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange(), LiveSectionMode.Watch);
        section.State.Should().Be(LiveSectionState.UpToDate);

        section.MarkStale("Pricing page changed", "hash-1", Now);
        section.State.Should().Be(LiveSectionState.Stale);
        section.StaleReason.Should().Be("Pricing page changed");
        section.LastInputsHash.Should().Be("hash-1");

        section.SetPendingSuggestions(1);
        section.State.Should().Be(LiveSectionState.ChangesWaiting);

        section.StartRun(Now);
        section.State.Should().Be(LiveSectionState.Running);
        section.FailRun("The model timed out.", final: false, Now);
        section.State.Should().Be(LiveSectionState.ChangesWaiting, "a retry follows");

        section.StartRun(Now);
        section.FailRun("The model timed out.", final: true, Now);
        section.State.Should().Be(LiveSectionState.Failing);
        section.LastError.Should().Be("The model timed out.");

        section.StartRun(Now);
        section.CompleteRun("hash-2", changed: true, Now);
        section.State.Should().Be(LiveSectionState.ChangesWaiting);
        section.LastChangedAt.Should().Be(Now);
        section.SetPendingSuggestions(0);
        section.State.Should().Be(LiveSectionState.UpToDate, "its text was brought up to date");
    }

    [Fact]
    public void State_IsUpdateDue_WhileAChangeWaitsForItsRun_AndKeptAsWritten_AfterARejection()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        section.MarkInputsChanged(TriggerType.SourceChange, Now, TimeSpan.FromMinutes(2));
        Assert.Equal(LiveSectionState.UpdateDue, section.State);
        section.TakePendingInputs();

        section.KeepAsWritten(Now);
        Assert.Equal(LiveSectionState.KeptAsWritten, section.State);
        Assert.Null(section.LastChangedAt);
        section.CompleteRun("hash", changed: false, Now);
        Assert.Equal(LiveSectionState.KeptAsWritten, section.State);
        section.RecordChange(Now);
        Assert.Equal(LiveSectionState.UpToDate, section.State);
        Assert.Equal(Now, section.LastChangedAt);
    }

    [Fact]
    public void KeepAsWritten_EndsAWatchSectionsStaleness()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange(), LiveSectionMode.Watch);
        section.MarkStale("Pricing page changed", "hash-1", Now);
        section.KeepAsWritten(Now);
        Assert.Equal(LiveSectionState.KeptAsWritten, section.State);
        section.ClearKept();
        Assert.Equal(LiveSectionState.UpToDate, section.State);
    }

    [Fact]
    public void Inputs_AreReplaced_KeepingWhatKeptInputsRemember()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        var pricing = Guid.NewGuid();
        var changelog = Guid.NewGuid();
        section.SetInputs([new(SectionInputKind.Source, pricing), new(SectionInputKind.Source, changelog)], Now).Should().BeTrue();
        var snapshot = Guid.NewGuid();
        section.Inputs[0].RecordSnapshotUsed(snapshot);

        section.SetInputs([new(SectionInputKind.Source, pricing), new(SectionInputKind.Source, changelog)], Now)
            .Should().BeFalse("nothing changed");
        section.SetInputs([new(SectionInputKind.Source, changelog), new(SectionInputKind.Source, pricing)], Now)
            .Should().BeTrue("the first counts when they disagree");
        section.SourceIds().Should().Equal(changelog, pricing);
        section.SetInputs([new(SectionInputKind.Source, pricing), new(SectionInputKind.Source, changelog, Enabled: false)], Now)
            .Should().BeTrue();

        section.Inputs.Single(i => i.SourceId == pricing).LastSnapshotId.Should().Be(snapshot);
        section.SourceIds().Should().Equal(pricing);
        section.SourceIds(enabledOnly: false).Should().BeEquivalentTo([pricing, changelog]);
    }

    [Fact]
    public void Inputs_RefuseRepeats_ItselfAndTooMany()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        var id = Guid.NewGuid();

        section.Invoking(s => s.SetInputs([new(SectionInputKind.Source, id), new(SectionInputKind.Source, id)], Now))
            .Should().Throw<RuleException>();
        section.Invoking(s => s.SetInputs([new(SectionInputKind.Section, s.Id)], Now))
            .Should().Throw<RuleException>();
        section.Invoking(s => s.SetInputs(Enumerable.Range(0, LiveSection.MaxInputs + 1)
                .Select(_ => new SectionInputSpec(SectionInputKind.Source, Guid.NewGuid())).ToList(), Now))
            .Should().Throw<RuleException>();
    }

    [Fact]
    public void APendingChange_IsTakenByARun_AndGivenBackIfItFails()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        var debounce = TimeSpan.FromMinutes(2);
        section.MarkInputsChanged(TriggerType.UpstreamChange, Now, debounce, depth: 3);
        section.MarkInputsChanged(TriggerType.SourceChange, Now.AddMinutes(1), debounce);
        section.InputsChangedAt.Should().Be(Now, "the first change sets the time");
        section.UpstreamDepth.Should().Be(0, "a change of the section's own source starts afresh");

        var taken = section.TakePendingInputs();
        taken!.DueAt.Should().Be(Now + debounce);
        section.InputsChangedAt.Should().BeNull();
        section.MarkInputsChanged(TriggerType.UpstreamChange, Now.AddMinutes(5), debounce, depth: 2); // arrives during the run

        section.RestorePendingInputs(taken);
        section.InputsChangedAt.Should().Be(Now, "the older change is kept");
        section.DueAt.Should().Be(Now + debounce);
    }

    [Fact]
    public void Settings_AreValidated_AndARunRelevantChangeIsReported()
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());

        section.Update("Plans", "Keep it current", LiveSectionMode.KeepCurrent, ChangesMode.ApplyAutomatically,
            new SectionRhythm(RhythmKind.Daily, new TimeOnly(9, 0), null, "Europe/Berlin"), AddPosition.Top, Now, TimeSpan.Zero)
            .Should().BeFalse("only the title, changes and rhythm changed");
        section.Update("Plans", "Only list paid plans", LiveSectionMode.KeepCurrent, ChangesMode.ApplyAutomatically,
            section.Rhythm, AddPosition.Top, Now, TimeSpan.Zero).Should().BeTrue();
        section.Rhythm.TimeZone.Should().Be("Europe/Berlin");

        section.Invoking(s => s.Update(" ", "", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst, s.Rhythm, AddPosition.Top, Now, TimeSpan.Zero))
            .Should().Throw<RuleException>();
        section.Invoking(s => s.Update("Plans", new string('x', LiveSection.MaxInstructionLength + 1), LiveSectionMode.KeepCurrent,
                ChangesMode.AskFirst, s.Rhythm, AddPosition.Top, Now, TimeSpan.Zero))
            .Should().Throw<RuleException>();
    }

    [Theory]
    [InlineData(LiveSectionMode.KeepCurrent, "", TriggerType.SourceChange, true)]
    [InlineData(LiveSectionMode.AddItems, "", TriggerType.SourceChange, false)]
    [InlineData(LiveSectionMode.AddItems, "One line per release", TriggerType.SourceChange, true)]
    [InlineData(LiveSectionMode.Watch, "", TriggerType.SourceChange, false)]
    [InlineData(LiveSectionMode.Watch, "", TriggerType.Manual, true)]
    public void OnlyRunsThatWriteTextNeedTheModel(LiveSectionMode mode, string instruction, TriggerType trigger, bool needsModel)
    {
        SectionRunPolicy.NeedsModel(SectionRhythmTests.Section(SectionRhythm.OnChange(), mode, instruction), trigger).Should().Be(needsModel);
    }

    [Fact]
    public void Items_KeepPublishedTimesInUtc_AndGoBackToPendingWhenSuperseded()
    {
        var published = new DateTimeOffset(2026, 11, 4, 9, 0, 0, TimeSpan.FromHours(2));
        var item = new LiveSectionItem(Guid.NewGuid(), Guid.NewGuid(), "guid-1", " v1.2 ", "https://example.com/v1.2", published, SectionItemState.Pending, Now);

        item.PublishedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
        item.PublishedAt.Should().Be(published);
        item.Title.Should().Be("v1.2");

        var suggestion = Guid.NewGuid();
        item.MarkAdded(suggestion, Now);
        item.SuggestionId.Should().Be(suggestion);
        item.ReturnToPending();
        item.State.Should().Be(SectionItemState.Pending);
        item.AddedAt.Should().BeNull();
    }
}

public class SuggestionTests
{
    private static readonly DateTime Now = new(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Person = Guid.NewGuid();

    private static Suggestion Make(params string[] blocks) => Suggestion.ForSectionRun(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Pricing", "Starter rose to $15.",
        blocks.Select(b => new SuggestionEditDraft(b, "replace", $"{b} new", SuggestionEditVerdict.Ok, [], [])).ToList(), Now);

    [Fact]
    public void APatch_SettlesWhatWasAppliedDirectly_AndWhatWaits()
    {
        var suggestion = Make("a", "b", "c");

        suggestion.RecordPatch([0], direct: true, applied: [0], new Dictionary<int, string>(), [], Now);
        suggestion.Status.Should().Be(SuggestionStatus.Pending, "two edits haven't been sent");
        suggestion.RecordPatch([1, 2], direct: false, applied: [0], new Dictionary<int, string> { [1] = "hash-mismatch" }, ["b"], Now);

        suggestion.Edits.Select(e => e.Status).Should().Equal(SuggestionEditStatus.Accepted, SuggestionEditStatus.Pending, SuggestionEditStatus.Conflict);
        suggestion.Edits[2].ConflictReason.Should().Be("hash-mismatch");
        suggestion.Status.Should().Be(SuggestionStatus.Pending);
        suggestion.Blocks.Should().Equal("b");

        suggestion.ResolveBlocks(accept: false, resolved: ["b"], stillPending: [], Person, Now).Should().BeFalse();
        suggestion.Status.Should().Be(SuggestionStatus.PartiallyAccepted, "one edit went in directly");
    }

    [Fact]
    public void AllDirect_IsAccepted_AndNothingApplied_StaysForTheRunToRemove()
    {
        var direct = Make("a");
        direct.RecordPatch([0], true, [0], new Dictionary<int, string>(), [], Now);
        direct.Status.Should().Be(SuggestionStatus.Accepted);
        direct.ResolvedByUserId.Should().BeNull();

        var conflicted = Make("a");
        conflicted.RecordPatch([0], false, [], new Dictionary<int, string> { [0] = "missing-block" }, [], Now);
        conflicted.AnyApplied.Should().BeFalse();
        conflicted.Status.Should().Be(SuggestionStatus.Pending);
    }

    [Fact]
    public void PartialAcceptance_ResolvesTheNamedBlocks_ThenTheRest()
    {
        var suggestion = Make("a", "b");
        suggestion.RecordPatch([0, 1], false, [0, 1], new Dictionary<int, string>(), ["a", "b"], Now);

        suggestion.ResolveBlocks(accept: true, resolved: ["a"], stillPending: ["b"], Person, Now).Should().BeTrue();
        suggestion.Status.Should().Be(SuggestionStatus.Pending);
        suggestion.Edits.Select(e => e.Status).Should().Equal(SuggestionEditStatus.Accepted, SuggestionEditStatus.Pending);

        suggestion.ResolveBlocks(accept: false, resolved: ["b"], stillPending: [], Person, Now).Should().BeFalse();
        suggestion.Status.Should().Be(SuggestionStatus.PartiallyAccepted);
        suggestion.ResolvedByUserId.Should().Be(Person);
        suggestion.AcceptedBlocks.Should().Equal("a");
        suggestion.RejectedBlocks.Should().Equal("b");
        // A block another request resolved at the same moment is recorded on the settled suggestion too.
        suggestion.ResolveBlocks(true, ["b"], stillPending: null, Person, Now).Should().BeTrue();
        suggestion.Status.Should().Be(SuggestionStatus.PartiallyAccepted);
    }

    [Fact]
    public void ASuggestionWhoseMarksGoAfterSomeWereAccepted_IsPartiallyAccepted_NotOrphaned()
    {
        var suggestion = Make("a", "b");
        suggestion.RecordPatch([0, 1], false, [0, 1], new Dictionary<int, string>(), ["a", "b"], Now);
        suggestion.ResolveBlocks(accept: true, resolved: ["a"], stillPending: ["b"], Person, Now);

        suggestion.Orphan(Now);

        suggestion.Status.Should().Be(SuggestionStatus.PartiallyAccepted, "the recorded blocks say one went in");
    }

    [Fact]
    public void InsertedBlocks_ResolveTheirOwnEdit()
    {
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Shipped", "Added 2.",
            [new SuggestionEditDraft("anchor", "insert_after", "- One", SuggestionEditVerdict.Ok, [], []),
             new SuggestionEditDraft("anchor", "insert_after", "- Two", SuggestionEditVerdict.Ok, [], [])], Now);
        suggestion.RecordPatch([0, 1], false, [0, 1], new Dictionary<int, string>(), ["n1", "n2"], Now,
            new Dictionary<int, IReadOnlyList<string>> { [0] = ["n1"], [1] = ["n2"] });
        suggestion.Edits.Select(e => e.Blocks.Single()).Should().Equal("n1", "n2");

        suggestion.ResolveBlocks(accept: true, resolved: ["n2"], stillPending: ["n1"], Person, Now).Should().BeTrue();
        suggestion.Edits.Select(e => e.Status).Should().Equal(SuggestionEditStatus.Pending, SuggestionEditStatus.Accepted);
        suggestion.Status.Should().Be(SuggestionStatus.Pending);

        suggestion.ResolveBlocks(accept: false, resolved: ["n1"], stillPending: [], Person, Now);
        suggestion.Status.Should().Be(SuggestionStatus.PartiallyAccepted, "one entry went in, one didn't");
    }

    [Fact]
    public void Superseding_AndOrphaning_CloseOnlyPendingSuggestions()
    {
        var superseded = Make("a");
        superseded.RecordPatch([0], false, [0], new Dictionary<int, string>(), ["a"], Now);
        superseded.Supersede(Now);
        superseded.Status.Should().Be(SuggestionStatus.Superseded);
        superseded.Edits.Single().Status.Should().Be(SuggestionEditStatus.Rejected);

        superseded.Orphan(Now);
        superseded.Status.Should().Be(SuggestionStatus.Superseded, "it was no longer pending");

        var orphaned = Make("a");
        orphaned.RecordPatch([0], false, [0], new Dictionary<int, string>(), ["a"], Now);
        orphaned.Orphan(Now);
        orphaned.Status.Should().Be(SuggestionStatus.Orphaned);
    }
}

public class CycleDetectionTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), D = Guid.NewGuid();

    [Fact]
    public void ReadingASectionThatReadsYou_IsACycle_DirectlyOrNot()
    {
        (Guid, Guid)[] edges = [(B, A), (C, B)]; // B reads A, C reads B

        CycleDetectionService.FindCycle(edges, A, [B]).Should().Be(B);
        CycleDetectionService.FindCycle(edges, A, [D, C]).Should().Be(C, "C reads A through B");
        CycleDetectionService.FindCycle(edges, A, [A]).Should().Be(A);
        CycleDetectionService.FindCycle(edges, C, [A, D]).Should().BeNull("reading further up is fine");
        CycleDetectionService.FindCycle(edges, D, [C]).Should().BeNull();
    }

    [Fact]
    public async Task ASectionsOwnEdges_AreReplaced_NotAddedTo()
    {
        var store = new Fakes.LiveSectionStore();
        var workspace = Guid.NewGuid();
        var a = SectionIn(workspace);
        var b = SectionIn(workspace);
        b.SetInputs([new(SectionInputKind.Section, a.Id)], DateTime.UtcNow); // b reads a
        store.Sections.AddRange([a, b]);
        var service = new CycleDetectionService(new Fakes.InMemoryLiveSectionRepository(store));

        (await service.FindCycleAsync(workspace, a.Id, [b.Id], default)).Should().Be(b.Id);
        // b dropping a and reading nothing: a may read b.
        (await service.FindCycleAsync(workspace, b.Id, [], default)).Should().BeNull();
        (await service.FindCycleAsync(Guid.NewGuid(), a.Id, [b.Id], default)).Should().BeNull("other workspaces' edges don't count");
    }

    private static LiveSection SectionIn(Guid workspace) =>
        new(Guid.NewGuid(), workspace, "S", "", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst, SectionRhythm.OnChange(),
            AddPosition.Top, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow);
}
