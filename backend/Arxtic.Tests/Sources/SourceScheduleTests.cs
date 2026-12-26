using Arxtic.Domain.Sources;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>The scheduling rules on <see cref="Source"/> and the snapshot entity.</summary>
public class SourceScheduleTests
{
    private static readonly DateTime Now = new(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ANewSource_IsDueAtOnce_AndDailyByDefault()
    {
        var source = new Source(Guid.NewGuid(), ConnectorType.WebPage, "Pricing", """{"url":"https://example.com"}""");

        source.CheckInterval.Should().Be(CheckInterval.Daily);
        source.NextCheckAt.Should().Be(source.CreatedAtUtc);
        source.LastChangedAt.Should().BeNull();
    }

    [Fact]
    public void ChangedSettings_MakeTheSourceDue_SameSettingsDoNot()
    {
        var source = new Source(Guid.NewGuid(), ConnectorType.Manual, "Notes", "one", CheckInterval.Manual);
        source.RecordCheck(Now, error: null, changed: true, nextCheckIn: null);
        source.NextCheckAt.Should().BeNull();

        source.UpdateConnectionConfig("one").Should().BeFalse();
        source.NextCheckAt.Should().BeNull();

        source.UpdateConnectionConfig("two").Should().BeTrue();
        source.NextCheckAt.Should().NotBeNull();
    }

    [Fact]
    public void RecordCheck_SchedulesTheNextCheck_AndTracksChangesAndHealth()
    {
        var source = new Source(Guid.NewGuid(), ConnectorType.Rss, "Feed", "https://example.com/feed");

        source.RecordCheck(Now, error: null, changed: true, TimeSpan.FromHours(1));
        source.NextCheckAt.Should().Be(Now.AddHours(1));
        source.LastChangedAt.Should().Be(Now);
        source.LastFetchedAtUtc.Should().Be(Now);
        source.HealthStatus.Should().Be(HealthStatus.Healthy);

        source.RecordCheck(Now.AddHours(1), error: null, changed: false, TimeSpan.FromHours(1));
        source.LastChangedAt.Should().Be(Now, "an unchanged check leaves it");

        source.RecordCheck(Now.AddHours(2), error: "The source answered 500.", changed: false, TimeSpan.FromHours(1));
        source.HealthStatus.Should().Be(HealthStatus.Unhealthy);
        source.NextCheckAt.Should().Be(Now.AddHours(3), "a failed check is retried on the next slot");
    }

    [Fact]
    public void UpdateCheckInterval_MovesTheNextCheck_FromTheLastFetch()
    {
        var source = new Source(Guid.NewGuid(), ConnectorType.Rss, "Feed", "https://example.com/feed");
        source.RecordCheck(Now, error: null, changed: true, TimeSpan.FromDays(1));

        source.UpdateCheckInterval(CheckInterval.Hourly, Now.AddMinutes(10));
        source.NextCheckAt.Should().Be(Now.AddHours(1));

        source.UpdateCheckInterval(CheckInterval.Every15Minutes, Now.AddMinutes(40));
        source.NextCheckAt.Should().Be(Now.AddMinutes(40), "the new interval has already passed since the last fetch");

        source.UpdateCheckInterval(CheckInterval.Manual, Now.AddMinutes(41));
        source.NextCheckAt.Should().Be(Now.AddMinutes(40), "a check that is already due still happens");
    }

    [Fact]
    public void UpdateCheckInterval_ToManual_ClearsAFutureCheck()
    {
        var source = new Source(Guid.NewGuid(), ConnectorType.Rss, "Feed", "https://example.com/feed");
        source.RecordCheck(Now, error: null, changed: true, TimeSpan.FromDays(1));

        source.UpdateCheckInterval(CheckInterval.Manual, Now.AddMinutes(5));

        source.NextCheckAt.Should().BeNull();
        source.Invoking(s => s.UpdateCheckInterval((CheckInterval)42, Now)).Should().Throw<RuleException>();
    }

    [Fact]
    public void Snapshot_CapsTheDiff_DropsOverlongValidators_AndDeduplicatesItemKeys()
    {
        var diff = string.Concat(Enumerable.Repeat("+a changed line\n", 3000));

        var snapshot = SourceSnapshot.Succeeded(
            Guid.NewGuid(), Now, "text", "hash", diff, ["a", "b", "a"], new string('x', 1001), "Mon, 02 Nov 2026 12:00:00 GMT");

        snapshot.DiffFromPrevious!.Length.Should().BeLessThanOrEqualTo(SourceSnapshot.MaxDiffChars);
        snapshot.DiffFromPrevious.Should().EndWith("... diff truncated ...\n");
        snapshot.ETag.Should().BeNull();
        snapshot.LastModified.Should().Be("Mon, 02 Nov 2026 12:00:00 GMT");
        snapshot.ItemKeys.Should().Equal("a", "b");
        snapshot.Status.Should().Be(SourceSnapshotStatus.Succeeded);

        snapshot.ClearValidators();
        snapshot.LastModified.Should().BeNull();
    }

    [Fact]
    public void Snapshot_KeepsItsItems_InFeedOrder_CutAndCapped()
    {
        var items = Enumerable.Range(0, 250)
            .Select(i => new SourceSnapshotItem($"k{i}", $"Item {i}", $"https://example.com/{i}", Now.AddHours(-i), i == 0 ? new string('t', 3000) : "short"))
            .ToList();

        var snapshot = SourceSnapshot.Succeeded(Guid.NewGuid(), Now, "text", "hash", null, items.Select(i => i.Key).ToList(), null, null, items);

        snapshot.Items.Should().HaveCount(SourceSnapshot.MaxItems);
        snapshot.Items.Select(i => i.Key).Should().Equal(items.Take(200).Select(i => i.Key), "feed order, the first 200");
        snapshot.Items[0].Text.Should().HaveLength(SourceSnapshot.MaxItemTextChars);
        snapshot.Items[1].Should().Be(items[1]);
        snapshot.ItemKeys.Should().HaveCount(250, "item_keys stays as it was");
        SourceSnapshot.Succeeded(Guid.NewGuid(), Now, "text", "hash", null, null, null, null).Items.Should().BeEmpty();
        SourceSnapshot.Failed(Guid.NewGuid(), Now, "down").Items.Should().BeEmpty();
    }

    [Fact]
    public void FailedSnapshot_KeepsACappedError_AndNoContent()
    {
        var snapshot = SourceSnapshot.Failed(Guid.NewGuid(), Now, new string('e', 3000));

        snapshot.Status.Should().Be(SourceSnapshotStatus.Failed);
        snapshot.Error!.Length.Should().Be(SourceSnapshot.MaxErrorChars);
        snapshot.Text.Should().BeNull();
        snapshot.ContentHash.Should().BeNull();
        snapshot.ItemKeys.Should().BeEmpty();
    }
}
