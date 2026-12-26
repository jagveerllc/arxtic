using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>A live section's copy for a duplicated document, and its Add new items entries (CONTRACTS C12).</summary>
public class LiveSectionCopyTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Debounce = TimeSpan.FromMinutes(2);

    [Fact]
    public void ACopy_KeepsTheSettingsInputsAndWhatItLastRead_ButAsksFirst()
    {
        var upstream = Guid.NewGuid();
        var mapped = Guid.NewGuid();
        var source = Guid.NewGuid();
        var snapshot = Guid.NewGuid();
        var section = new LiveSection(Guid.NewGuid(), Guid.NewGuid(), "Prices", "Plans and prices", LiveSectionMode.Watch,
            ChangesMode.ApplyAutomatically, new SectionRhythm(RhythmKind.Weekly, new TimeOnly(9, 0), DayOfWeek.Monday, "Europe/Paris"),
            AddPosition.Bottom, Guid.NewGuid(), Now.AddDays(-3), Now.AddDays(-3));
        section.SetInputs([new SectionInputSpec(SectionInputKind.Source, source, SeenSnapshotId: snapshot), new SectionInputSpec(SectionInputKind.Section, upstream)], Now.AddDays(-3));
        section.Inputs[0].RecordSnapshotUsed(snapshot);
        section.MarkStale("Prices changed", "inputs-hash", Now.AddDays(-1));
        section.Pause(Now.AddDays(-1));
        var documentId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var by = Guid.NewGuid();

        var copy = section.CopyFor(documentId, id, by, Now, s => s == upstream ? mapped : s, catchUp: false, Debounce);

        copy.Id.Should().Be(id);
        copy.DocumentId.Should().Be(documentId);
        copy.WorkspaceId.Should().Be(section.WorkspaceId);
        copy.Title.Should().Be("Prices");
        copy.Instruction.Should().Be("Plans and prices");
        copy.Mode.Should().Be(LiveSectionMode.Watch);
        copy.Changes.Should().Be(ChangesMode.AskFirst);
        copy.Rhythm.Should().Be(section.Rhythm);
        copy.AddPosition.Should().Be(AddPosition.Bottom);
        copy.CreatedByUserId.Should().Be(by);
        copy.PlacedAt.Should().Be(Now);
        copy.Status.Should().Be(LiveSectionStatus.Paused);
        copy.StaleReason.Should().Be("Prices changed");
        copy.LastInputsHash.Should().Be("inputs-hash");
        copy.InputsChangedAt.Should().BeNull();
        copy.Inputs.Select(i => (i.Kind, i.TargetId)).Should().Equal((SectionInputKind.Source, source), (SectionInputKind.Section, mapped));
        copy.Inputs[0].LastSnapshotId.Should().Be(snapshot);
        copy.Inputs[0].LastSeenSnapshotId.Should().Be(snapshot);
        copy.Inputs.Should().OnlyContain(i => i.SectionId == id);
        section.Inputs[1].TargetId.Should().Be(upstream, "the original is left as it is");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void ACopyOfASectionBehindItsInputs_HasAChangePending_AndForgetsItsInputsHash(bool catchUp, bool running, bool pending)
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange());
        section.StartRun(Now.AddHours(-2));
        section.CompleteRun("inputs-hash", changed: true, Now.AddHours(-2));
        if (running)
            section.StartRun(Now.AddMinutes(-1));
        if (pending)
            section.MarkInputsChanged(TriggerType.UpstreamChange, Now.AddMinutes(-1), Debounce);

        var copy = section.CopyFor(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, s => s, catchUp, Debounce);

        copy.LastInputsHash.Should().BeNull();
        copy.InputsChangedAt.Should().Be(Now);
        copy.InputsChangedBy.Should().Be(pending ? TriggerType.UpstreamChange : TriggerType.SourceChange);
        copy.DueAt.Should().NotBeNull();
        copy.State.Should().NotBe(LiveSectionState.Running);
    }

    [Fact]
    public void AnEntryAddedByAWaitingSuggestion_IsPendingAgainInTheCopy()
    {
        var sectionId = Guid.NewGuid();
        var copyId = Guid.NewGuid();
        var item = new LiveSectionItem(sectionId, Guid.NewGuid(), "v1.1", "Version 1.1", "https://example.com/v1.1",
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), SectionItemState.Pending, Now.AddDays(-2));
        item.MarkAdded(Guid.NewGuid(), Now.AddDays(-1));

        var waiting = item.CopyFor(copyId, returnToPending: true);
        var kept = item.CopyFor(copyId, returnToPending: false);

        waiting.SectionId.Should().Be(copyId);
        waiting.State.Should().Be(SectionItemState.Pending);
        waiting.AddedAt.Should().BeNull();
        waiting.SuggestionId.Should().BeNull();
        waiting.FirstSeenAt.Should().Be(Now.AddDays(-2));
        waiting.Title.Should().Be("Version 1.1");
        kept.State.Should().Be(SectionItemState.Added);
        kept.AddedAt.Should().Be(Now.AddDays(-1));
        kept.SuggestionId.Should().BeNull();
        item.SectionId.Should().Be(sectionId);
    }
}
