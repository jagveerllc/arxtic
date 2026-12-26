using Arxtic.Application.LiveSections;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// Daily and weekly slots are wall-clock times in an IANA zone: right on either side of a daylight saving change, in
/// the gap of a spring-forward day (moved forward by the gap) and in the repeated hour of a fall-back day (the first).
/// </summary>
public class SectionRhythmTests
{
    private static DateTime Utc(string iso) => DateTime.SpecifyKind(DateTime.Parse(iso, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private static SectionRhythm Daily(string time, string zone) => new(RhythmKind.Daily, TimeOnly.Parse(time), null, zone);

    [Theory]
    // Berlin springs forward on 2026-03-29 (CET +1 to CEST +2): 09:00 is 08:00Z the day before, 07:00Z that day.
    [InlineData("09:00", "Europe/Berlin", "2026-03-29T07:30:00", "2026-03-29T07:00:00")]
    [InlineData("09:00", "Europe/Berlin", "2026-03-29T06:59:00", "2026-03-28T08:00:00")]
    // 02:30 doesn't exist that day: it moves forward by the gap, to 03:30 CEST.
    [InlineData("02:30", "Europe/Berlin", "2026-03-29T12:00:00", "2026-03-29T01:30:00")]
    // Berlin falls back on 2026-10-25: 02:30 happens twice, and the first (CEST) is the slot.
    [InlineData("02:30", "Europe/Berlin", "2026-10-25T01:00:00", "2026-10-25T00:30:00")]
    [InlineData("02:30", "Europe/Berlin", "2026-10-25T00:20:00", "2026-10-24T00:30:00")]
    // New York springs forward on 2026-03-08 and falls back on 2026-11-01.
    [InlineData("09:00", "America/New_York", "2026-03-08T13:30:00", "2026-03-08T13:00:00")]
    [InlineData("09:00", "America/New_York", "2026-03-08T12:59:00", "2026-03-07T14:00:00")]
    [InlineData("02:30", "America/New_York", "2026-03-08T12:00:00", "2026-03-08T07:30:00")]
    [InlineData("01:30", "America/New_York", "2026-11-01T06:00:00", "2026-11-01T05:30:00")]
    // Sydney leaves daylight saving on 2026-04-05 (AEDT +11 to AEST +10).
    [InlineData("09:00", "Australia/Sydney", "2026-04-04T23:30:00", "2026-04-04T23:00:00")]
    [InlineData("09:00", "Australia/Sydney", "2026-04-04T22:30:00", "2026-04-03T22:00:00")]
    // A half-hour offset without daylight saving, and UTC.
    [InlineData("09:00", "Asia/Kolkata", "2026-11-04T04:00:00", "2026-11-04T03:30:00")]
    [InlineData("09:00", "UTC", "2026-11-04T08:59:59", "2026-11-03T09:00:00")]
    [InlineData("09:00", "UTC", "2026-11-04T09:00:00", "2026-11-04T09:00:00")]
    public void DailySlots_FollowTheZonesClock(string time, string zone, string now, string expected)
    {
        Daily(time, zone).LatestSlot(Utc(now)).Should().Be(Utc(expected));
    }

    [Theory]
    // Monday 09:00 in Berlin: on a Wednesday it was this Monday; just before Monday's slot it was the Monday before,
    // which was CET again after the fall-back on the 25th.
    [InlineData("2026-11-04T12:00:00", "2026-11-02T08:00:00")]
    [InlineData("2026-11-02T07:59:00", "2026-10-26T08:00:00")]
    [InlineData("2026-11-02T08:00:00", "2026-11-02T08:00:00")]
    // The Monday before the change was still CEST.
    [InlineData("2026-10-25T12:00:00", "2026-10-19T07:00:00")]
    public void WeeklySlots_AreOnTheirWeekday(string now, string expected)
    {
        new SectionRhythm(RhythmKind.Weekly, new TimeOnly(9, 0), DayOfWeek.Monday, "Europe/Berlin")
            .LatestSlot(Utc(now)).Should().Be(Utc(expected));
    }

    [Fact]
    public void OnChange_HasNoSlot_AndDefaultsToUtc()
    {
        var rhythm = SectionRhythm.OnChange();

        rhythm.LatestSlot(DateTime.UtcNow).Should().BeNull();
        rhythm.TimeZone.Should().Be("UTC");
        rhythm.Time.Should().BeNull();
    }

    [Theory]
    [InlineData(RhythmKind.Daily, null, null, "UTC")]
    [InlineData(RhythmKind.Weekly, "09:00", null, "UTC")]
    [InlineData(RhythmKind.Daily, "09:00", null, "Mars/Olympus_Mons")]
    [InlineData(RhythmKind.Daily, "09:00", null, "Pacific Standard Time")]
    public void BadRhythms_AreRefused(RhythmKind kind, string? time, DayOfWeek? weekday, string zone)
    {
        var act = () => new SectionRhythm(kind, time is null ? null : TimeOnly.Parse(time), weekday, zone);

        act.Should().Throw<RuleException>();
    }

    [Theory]
    // Lord Howe: +10:30 / +11:00, a 30-minute shift. 2026-10-04 springs forward at 02:00; 02:15 doesn't exist.
    [InlineData("Australia/Lord_Howe", 2, 15, "2026-10-03T15:45:00Z")]
    // 2026-04-05 falls back 02:00 to 01:30; 01:45 happens twice, the first at +11:00.
    [InlineData("Australia/Lord_Howe", 1, 45, "2026-04-04T14:45:00Z")]
    // Chatham: +12:45 / +13:45. 2026-09-27 02:45 to 03:45; 03:00 doesn't exist.
    [InlineData("Pacific/Chatham", 3, 0, "2026-09-26T14:15:00Z")]
    [InlineData("Asia/Kathmandu", 9, 0, "2026-11-04T03:15:00Z")]
    // Santiago: daylight saving starts 2026-09-06 at 24:00; 00:30 doesn't exist.
    [InlineData("America/Santiago", 0, 30, "2026-09-06T04:30:00Z")]
    // Santiago: it ends 2026-04-04 at 24:00, back to 23:00; 23:30 happens twice, the first at -03.
    [InlineData("America/Santiago", 23, 30, "2026-04-05T02:30:00Z")]
    // Dublin, whose zone data has negative daylight saving: 2026-03-29 01:00 to 02:00, then 2026-10-25 back.
    [InlineData("Europe/Dublin", 1, 30, "2026-03-29T01:30:00Z")]
    [InlineData("Europe/Dublin", 1, 30, "2026-10-25T00:30:00Z")]
    // St John's -03:30 / -02:30: 2026-03-08 02:00 to 03:00; 02:30 doesn't exist.
    [InlineData("America/St_Johns", 2, 30, "2026-03-08T06:00:00Z")]
    [InlineData("Australia/Sydney", 2, 30, "2026-10-03T16:30:00Z")]
    [InlineData("Australia/Sydney", 2, 30, "2026-04-04T15:30:00Z")]
    public void Slots_InUnusualZones_AreTheLatestAndTheNext(string zone, int hour, int minute, string slot)
    {
        var rhythm = new SectionRhythm(RhythmKind.Daily, new TimeOnly(hour, minute), null, zone);
        var at = Utc(slot.TrimEnd('Z'));

        rhythm.LatestSlot(at).Should().Be(at);
        rhythm.LatestSlot(at.AddMinutes(-1)).Should().BeBefore(at.AddHours(-20), "a minute before, the last slot was the day before");
        rhythm.NextSlot(at).Should().Be(at);
        rhythm.NextSlot(at.AddMinutes(-1)).Should().Be(at);
        rhythm.NextSlot(at.AddMinutes(1)).Should().BeAfter(at.AddHours(20));
    }

    [Fact]
    public void AWeeklySlot_InDublinsSpringGap_MovesForwardByTheGap()
    {
        var rhythm = new SectionRhythm(RhythmKind.Weekly, new TimeOnly(1, 15), DayOfWeek.Sunday, "Europe/Dublin");
        var slot = Utc("2026-03-29T01:15:00"); // 02:15 local, an hour after the missing 01:15.

        rhythm.NextSlot(slot.AddMinutes(-1)).Should().Be(slot);
        rhythm.LatestSlot(slot.AddMinutes(-1)).Should().Be(slot.AddDays(-7));
        rhythm.LatestSlot(slot).Should().Be(slot);
        rhythm.NextSlot(slot.AddMinutes(1)).Should().Be(Utc("2026-04-05T00:15:00"));
    }

    [Fact]
    public void AWeeklySlot_IsOncePerWeek_AcrossAFallBack()
    {
        // Sunday 01:30 in New York; 2026-11-01 is the fall-back Sunday, when 01:30 happens twice.
        var rhythm = new SectionRhythm(RhythmKind.Weekly, new TimeOnly(1, 30), DayOfWeek.Sunday, "America/New_York");
        var first = Utc("2026-11-01T05:30:00"); // 01:30 EDT

        rhythm.LatestSlot(first).Should().Be(first);
        rhythm.LatestSlot(first.AddHours(1)).Should().Be(first, "the repeated 01:30 EST is not a second slot");
        rhythm.LatestSlot(first.AddDays(6)).Should().Be(first);
        rhythm.NextSlot(first.AddMinutes(1)).Should().Be(Utc("2026-11-08T06:30:00"), "a week later, in EST");
    }

    [Fact]
    public void OnChange_IsDue_OnceTheDebounceHasPassed_SinceTheFirstChange()
    {
        var now = Utc("2026-11-04T12:00:00");
        var debounce = TimeSpan.FromSeconds(120);
        var section = Section(SectionRhythm.OnChange());
        section.MarkInputsChanged(TriggerType.SourceChange, now.AddSeconds(-119), debounce);
        section.MarkInputsChanged(TriggerType.SourceChange, now.AddSeconds(-1), debounce); // a later change doesn't push it back

        section.DueAt.Should().Be(now.AddSeconds(1));
        SectionRunPolicy.DueTrigger(section).Should().Be(TriggerType.SourceChange);
    }

    [Fact]
    public void Daily_IsDue_AtTheFirstSlotAfterTheChange_Once()
    {
        var section = Section(Daily("09:00", "Europe/Berlin"));
        section.MarkInputsChanged(TriggerType.SourceChange, Utc("2026-11-04T09:00:00"), TimeSpan.Zero); // 10:00 local, after today's slot

        section.DueAt.Should().Be(Utc("2026-11-05T08:00:00"));
        SectionRunPolicy.DueTrigger(section).Should().Be(TriggerType.Schedule);

        section.TakePendingInputs();
        section.DueAt.Should().BeNull();
    }

    [Fact]
    public void ChangingTheRhythm_MovesAPendingChangesDueTime()
    {
        var section = Section(Daily("09:00", "UTC"));
        section.MarkInputsChanged(TriggerType.SourceChange, Utc("2026-11-04T10:00:00"), TimeSpan.FromMinutes(2));
        section.DueAt.Should().Be(Utc("2026-11-05T09:00:00"));

        section.Update(section.Title, section.Instruction, section.Mode, section.Changes, SectionRhythm.OnChange(), section.AddPosition,
            Utc("2026-11-04T11:00:00"), TimeSpan.FromMinutes(2));

        section.DueAt.Should().Be(Utc("2026-11-04T10:02:00"), "On change: the change plus the debounce");
    }

    [Fact]
    public void ASettingsChange_KeepsItsRequester_AndAContentChangeOrUpdateNowOutranksIt()
    {
        var editor = Guid.NewGuid();
        var presser = Guid.NewGuid();
        var at = Utc("2026-11-04T10:00:00");
        var section = Section(Daily("09:00", "UTC"));

        section.MarkInputsChanged(TriggerType.SettingsChange, at, TimeSpan.Zero, editor);
        SectionRunPolicy.DueTrigger(section).Should().Be(TriggerType.SettingsChange, "never Manual for a pending change");
        section.InputsChangedByUserId.Should().Be(editor);
        section.DueAt.Should().Be(Utc("2026-11-05T09:00:00"), "it runs once at the section's rhythm");

        section.MarkInputsChanged(TriggerType.SourceChange, at.AddMinutes(5), TimeSpan.Zero);
        section.InputsChangedBy.Should().Be(TriggerType.SourceChange);
        section.InputsChangedByUserId.Should().BeNull("a content change isn't charged to the editor");
        SectionRunPolicy.DueTrigger(section).Should().Be(TriggerType.Schedule);

        section.MarkInputsChanged(TriggerType.Manual, at.AddMinutes(10), TimeSpan.Zero, presser);
        SectionRunPolicy.DueTrigger(section).Should().Be(TriggerType.Manual);
        section.InputsChangedByUserId.Should().Be(presser);
        section.DueAt.Should().Be(at.AddMinutes(10), "an Update now is due at once");
        section.InputsChangedAt.Should().Be(at, "the first change sets the time");

        section.MarkInputsChanged(TriggerType.SettingsChange, at.AddMinutes(11), TimeSpan.Zero, editor);
        section.InputsChangedBy.Should().Be(TriggerType.Manual, "a lower rank doesn't take over");
    }

    [Fact]
    public void AWatchSectionsSettingsChange_NeverNeedsTheModel()
    {
        var watch = Section(SectionRhythm.OnChange(), LiveSectionMode.Watch, "Watch pricing");
        watch.MarkInputsChanged(TriggerType.SettingsChange, DateTime.UtcNow, TimeSpan.Zero, Guid.NewGuid());

        var trigger = SectionRunPolicy.DueTrigger(watch);
        trigger.Should().Be(TriggerType.SettingsChange);
        SectionRunPolicy.NeedsModel(watch, trigger).Should().BeFalse("it only notes its new inputs");
    }

    internal static LiveSection Section(SectionRhythm rhythm, LiveSectionMode mode = LiveSectionMode.KeepCurrent, string instruction = "Keep it current") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Pricing", instruction, mode, ChangesMode.AskFirst, rhythm, AddPosition.Top,
            Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow);
}
