using System.Net;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources;

public class SourceCheckerTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly ScriptedConnector _connector = new();
    private readonly ReadabilityLog _readability = new();

    private SourceChecker Checker(SourcesOptions? options = null) =>
        new(_sources, _snapshots, new FakeConnectorFactory(_connector), _projects, _workspaces,
            _readability, Options.Create(options ?? new SourcesOptions()), _time,
            NullLogger<SourceChecker>.Instance);

    private Source AddSource(CheckInterval interval = CheckInterval.Hourly, ConnectorType type = ConnectorType.WebPage)
    {
        var workspace = TestWorkspaces.Personal();
        _workspaces.Workspaces.Add(workspace);
        var project = new Project("Research", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        var source = new Source(project.Id, type, "Pricing", """{"url":"https://example.com"}""", interval);
        _sources.Sources.Add(source);
        return source;
    }

    [Fact]
    public async Task FirstCheck_IsChanged_StoresTheSnapshot_AndReportsEveryItemAsNew()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("# Feed\r\n\r\nItem one  \n", "text/markdown", "\"v1\"", null,
            [new SourceItem("a", "One", null, null, null), new SourceItem("b", "Two", null, null, null)]));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.FirstFill);

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        result.Error.Should().BeNull();
        result.NewItems.Select(i => i.Key).Should().Equal("a", "b");
        var snapshot = _snapshots.Snapshots.Should().ContainSingle().Subject;
        result.SnapshotId.Should().Be(snapshot.Id);
        result.ContentHash.Should().Be(snapshot.ContentHash).And.Be(SourceText.Hash("# Feed Item one"));
        snapshot.Text.Should().Be("# Feed\n\nItem one");
        snapshot.DiffFromPrevious.Should().BeNull();
        snapshot.ItemKeys.Should().Equal("a", "b");
        snapshot.Items.Should().Equal(new SourceSnapshotItem("a", "One", null, null, null), new SourceSnapshotItem("b", "Two", null, null, null));
        snapshot.ETag.Should().Be("\"v1\"");
        snapshot.FetchedAtUtc.Should().Be(Start.UtcDateTime);
        source.LastChangedAt.Should().Be(Start.UtcDateTime);
        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddHours(1));
        source.HealthStatus.Should().Be(HealthStatus.Healthy);
        _connector.Validators.Should().Equal([null], "there is nothing to send conditionally yet");
        _sources.SaveCount.Should().Be(1);
    }

    [Fact]
    public async Task EveryCheck_IsCounted_ByConnectorReasonAndOutcome()
    {
        using var metrics = new MetricsRecorder();
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("Item one", "text/plain", null, null, []))
            .Returns(ConnectorFetch.Content("Item one", "text/plain", null, null, []));

        await Checker().CheckAsync(source.Id, SourceCheckReason.FirstFill);
        await Checker().CheckAsync(source.Id, SourceCheckReason.Manual);

        metrics.Of("arxtic.source.checks").Select(m => (m.Tags["arxtic.connector"], m.Tags["arxtic.check.reason"], m.Tags["arxtic.check.outcome"]))
            .Should().Equal(("webpage", "firstfill", "changed"), ("webpage", "manual", "unchanged"));
        metrics.Of("arxtic.source.check.duration").Should().HaveCount(2);
    }

    [Fact]
    public async Task SameContent_IsUnchanged_StoresNothingNew_AndRefreshesTheValidators()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("Price: “$10”", "text/markdown", "\"v1\""));
        var first = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));
        _connector.Returns(ConnectorFetch.Content("Price:   \"$10\"\n", "text/markdown", "\"v2\"", "Mon, 02 Nov 2026 13:00:00 GMT"));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        result.SnapshotId.Should().Be(first.SnapshotId);
        result.ContentHash.Should().Be(first.ContentHash);
        result.NewItems.Should().BeEmpty();
        var snapshot = _snapshots.Snapshots.Should().ContainSingle().Subject;
        snapshot.ETag.Should().Be("\"v2\"");
        snapshot.LastModified.Should().Be("Mon, 02 Nov 2026 13:00:00 GMT");
        _connector.Validators[1].Should().Be(new ConnectorValidators("\"v1\"", null));
        source.LastChangedAt.Should().Be(Start.UtcDateTime);
        source.LastFetchedAtUtc.Should().Be(Start.UtcDateTime.AddHours(1));
        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddHours(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASourceEditedWhileItIsRead_IsReadAgainWithItsNewSettings(bool readable)
    {
        var source = AddSource(CheckInterval.Weekly);
        _connector.Returns(() =>
        {
            source.UpdateConnectionConfig("""{"url":"https://example.com/right"}""");
            return readable ? ConnectorFetch.Content("The wrong page", "text/markdown", "\"wrong\"") : throw new SourceReadException("No such page.");
        });

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.FirstFill);

        result.Outcome.Should().Be(SourceCheckOutcome.Busy, "its job runs again");
        _snapshots.Snapshots.Should().BeEmpty();
        (source.HealthStatus, source.LastFetchedAtUtc, _sources.SaveCount).Should().Be((HealthStatus.Unknown, null, 0));
        source.NextCheckAt.Should().Be(source.UpdatedAtUtc, "it is due since the edit");

        _connector.Returns(ConnectorFetch.Content("The right page", "text/markdown"));
        (await Checker().CheckAsync(source.Id, SourceCheckReason.FirstFill)).Outcome.Should().Be(SourceCheckOutcome.Changed);
        _connector.Validators.Should().Equal([null, null]);
    }

    [Fact]
    public async Task AnIntervalChosenWhileTheSourceIsRead_CountsAtOnce_AndADeletedSourceIsLeftAlone()
    {
        var source = AddSource(CheckInterval.Manual);
        _connector.Returns(() =>
        {
            source.UpdateCheckInterval(CheckInterval.Daily, _time.GetUtcNow().UtcDateTime);
            return ConnectorFetch.Content("v1", "text/markdown");
        });
        await Checker().CheckAsync(source.Id, SourceCheckReason.Manual);
        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddDays(1));

        _connector.Returns(() =>
        {
            _sources.Sources.Remove(source);
            return ConnectorFetch.Content("v2", "text/markdown");
        });
        (await Checker().CheckAsync(source.Id, SourceCheckReason.Manual)).Outcome.Should().Be(SourceCheckOutcome.Failed);
        _snapshots.Snapshots.Should().ContainSingle();
    }

    [Fact]
    public async Task AHooksCheck_OrOneAfterAHookArrived_TellsTheConnectorAChangeWasReported()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("v1", "text/markdown", "\"v1\""));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        for (var i = 0; i < 3; i++)
            _connector.Returns(ConnectorFetch.Unmodified("\"v1\""));

        _time.Advance(TimeSpan.FromHours(1));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Webhook);
        _time.Advance(TimeSpan.FromHours(1));
        source.NoteHookPending(_time.GetUtcNow().UtcDateTime.AddSeconds(-1)); // merged into a scheduled check
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        _connector.Validators.Skip(1).Select(v => v!.Hinted).Should().Equal(true, true, false);
    }

    [Fact]
    public async Task NotModified_IsUnchanged_AndKeepsTheValidatorsTheServerDidNotRepeat()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain", "\"v1\"", "Mon, 02 Nov 2026 12:00:00 GMT"))
            .Returns(ConnectorFetch.Unmodified());
        var first = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        result.SnapshotId.Should().Be(first.SnapshotId);
        _snapshots.Snapshots.Single().ETag.Should().Be("\"v1\"");
        _snapshots.Snapshots.Single().LastModified.Should().Be("Mon, 02 Nov 2026 12:00:00 GMT");
    }

    [Fact]
    public async Task AWebPage_ThatOnlyChangedARelativeTimeOrEmphasis_IsUnchanged_AndKeepsItsSnapshot()
    {
        var source = AddSource();
        _connector
            .Returns(ConnectorFetch.Content("# Pricing\n\nPro is *$10*. Edited 19 days ago.", "text/markdown", "\"v1\""))
            .Returns(ConnectorFetch.Content("# Pricing\n\nPro is $10. Edited 20 days ago.", "text/markdown", "\"v2\""));
        var first = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        result.SnapshotId.Should().Be(first.SnapshotId!.Value);
        var snapshot = _snapshots.Snapshots.Should().ContainSingle().Subject;
        snapshot.Text.Should().Contain("19 days ago");
        snapshot.ETag.Should().Be("\"v2\"");
        source.LastChangedAt.Should().Be(Start.UtcDateTime);
    }

    [Fact]
    public async Task AWebPage_WhosePriceChanged_IsChanged_EvenWhenItsRelativeTimeChangedToo()
    {
        var source = AddSource();
        _connector
            .Returns(ConnectorFetch.Content("Pro is $10. Edited 19 days ago.", "text/markdown"))
            .Returns(ConnectorFetch.Content("Pro is $12. Edited just now.", "text/markdown"));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        _snapshots.Snapshots.Should().HaveCount(2);
    }

    [Fact]
    public async Task OtherConnectors_StillCountARelativeTimeAsAChange()
    {
        var source = AddSource(type: ConnectorType.Api);
        _connector
            .Returns(ConnectorFetch.Content("Deployed 19 days ago", "text/plain"))
            .Returns(ConnectorFetch.Content("Deployed 20 days ago", "text/plain"));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
    }

    [Fact]
    public async Task NewContent_IsChanged_WithADiff_AndOnlyTheItemsNotSeenBefore()
    {
        var source = AddSource();
        _connector
            .Returns(ConnectorFetch.Content("# Releases\n\nv1", "text/markdown", items: [new SourceItem("r1", "v1", null, null, null)]))
            .Returns(ConnectorFetch.Content("# Releases\n\nv2\nv1", "text/markdown", items:
            [
                new SourceItem("r2", "v2", "https://example.com/v2", Start, "Notes"),
                new SourceItem("r1", "v1", null, null, null)
            ]));
        var first = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Webhook);

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        result.SnapshotId.Should().NotBe(first.SnapshotId!.Value);
        result.NewItems.Should().ContainSingle().Which.Should().Be(new SourceItem("r2", "v2", "https://example.com/v2", Start, "Notes"));
        var latest = _snapshots.Snapshots.Last();
        latest.DiffFromPrevious.Should().Be("--- previous\n+++ current\n@@ -1,3 +1,4 @@\n # Releases\n \n+v2\n v1\n");
        latest.ItemKeys.Should().Equal("r2", "r1");
        source.LastChangedAt.Should().Be(Start.UtcDateTime.AddHours(1));
    }

    [Fact]
    public async Task AFailedFetch_IsFailed_RecordsAFailedSnapshot_AndKeepsTheCurrentContent()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain", "\"v1\""))
            .Throws(SourceReadException.For(HttpStatusCode.NotFound));
        var first = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Manual);

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.SnapshotId.Should().BeNull();
        result.ContentHash.Should().BeNull();
        result.Error.Should().Be("There is nothing at the source's address any more (404).");
        var failed = _snapshots.Snapshots.Last();
        failed.Status.Should().Be(SourceSnapshotStatus.Failed);
        failed.Error.Should().Be(result.Error);
        (await _snapshots.GetLatestSucceededAsync(source.Id))!.Id.Should().Be(first.SnapshotId!.Value);
        source.HealthStatus.Should().Be(HealthStatus.Unhealthy);
        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddHours(2));
        source.LastChangedAt.Should().Be(Start.UtcDateTime);
    }

    [Fact]
    public async Task AFailure_IsSaidInItsOwnWords_OnlyWhenTheyWereWrittenForPeople()
    {
        var source = AddSource();
        _connector.Throws(new OutboundException("example.com didn't answer within 10 seconds.", mayWorkLater: true)).Throws(new FormatException("internal detail"));

        Assert.Equal("example.com didn't answer within 10 seconds.", (await Checker().CheckAsync(source.Id, SourceCheckReason.Manual)).Error);
        Assert.Equal("The source couldn't be read.", (await Checker().CheckAsync(source.Id, SourceCheckReason.Manual)).Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "The source refused access (403). It may need a sign-in, or not allow automatic reading.")]
    [InlineData(HttpStatusCode.NotFound, "There is nothing at the source's address any more (404).")]
    [InlineData(HttpStatusCode.TooManyRequests, "The source limits how often it can be read (429).")]
    [InlineData(HttpStatusCode.BadGateway, "The source has a problem of its own right now (502).")]
    [InlineData(HttpStatusCode.BadRequest, "The source answered 400 (BadRequest).")]
    public void AnErrorStatus_IsSaidInWords(HttpStatusCode status, string message) =>
        Assert.Equal(message, SourceReadException.For(status).Message);

    [Fact]
    public async Task ASourceThatFailsTwiceInARow_IsUnreadable_UntilItReadsAgain_AndEachChangeIsToldOnce()
    {
        var source = AddSource(CheckInterval.Weekly);
        var gone = SourceReadException.For(HttpStatusCode.NotFound);
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain")).Throws(gone).Throws(gone).Throws(gone)
            .Returns(ConnectorFetch.Content("Text", "text/plain"));

        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        var read = source.LastReadAtUtc;
        _time.Advance(TimeSpan.FromDays(7));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        Assert.False(source.IsUnreadable, "one failure can be a hiccup");
        Assert.Equal(_time.GetUtcNow().UtcDateTime + Source.RetryFailedAfter, source.NextCheckAt);
        Assert.Equal(read, source.LastReadAtUtc);

        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        Assert.True(source.IsUnreadable);
        Assert.Equal(_time.GetUtcNow().UtcDateTime + 4 * Source.RetryFailedAfter, source.NextCheckAt);
        Assert.Equal("There is nothing at the source's address any more (404).", source.LastError);

        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        Assert.False(source.IsUnreadable);
        Assert.Null(source.LastError);
        Assert.Equal([(source.Id, true), (source.Id, false)], _readability.Changes);
    }

    [Fact]
    public async Task ABusyConnector_IsBusy_RecordsNothing_AndLeavesTheSourceAlone()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain")).Throws(new SourceBusyException("Every slot is busy."));
        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);
        var (health, due, changed) = (source.HealthStatus, source.NextCheckAt, source.LastChangedAt);
        var saves = _sources.SaveCount;

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Should().BeEquivalentTo(new SourceCheckResult(source.Id, null, SourceCheckOutcome.Busy, null, [], "Every slot is busy."));
        _snapshots.Snapshots.Should().ContainSingle("only the first check's snapshot");
        (source.HealthStatus, source.NextCheckAt, source.LastChangedAt).Should().Be((health, due, changed));
        _sources.SaveCount.Should().Be(saves);
    }

    [Fact]
    public async Task NotModified_WithoutAnEarlierSnapshot_IsAFailure()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Unmodified("\"v1\""));

        var result = await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Contain("not modified");
    }

    [Fact]
    public async Task TheNextCheck_UsesThePlanFloor_WhenItIsLongerThanTheSourceInterval()
    {
        var source = AddSource(CheckInterval.Every15Minutes);
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain"));
        TestWorkspaces.SetPlan(_workspaces.Workspaces.Single(), TestWorkspaces.Limited(EntitlementKeys.Limits.MinCheckInterval, 360));

        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        source.CheckInterval.Should().Be(CheckInterval.Every15Minutes, "the setting stays; only the schedule follows the floor");
        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddHours(6));
    }

    [Fact]
    public async Task TheNextCheck_UsesTheServerFloor()
    {
        var source = AddSource(CheckInterval.Every15Minutes);
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain"));

        await Checker(options: new SourcesOptions { MinCheckInterval = CheckInterval.Daily }).CheckAsync(source.Id, SourceCheckReason.Schedule);

        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddDays(1));
    }

    [Fact]
    public async Task AManualSource_HasNoNextCheck()
    {
        var source = AddSource(CheckInterval.Manual);
        _connector.Returns(ConnectorFetch.Content("Text", "text/plain"));

        await Checker().CheckAsync(source.Id, SourceCheckReason.Manual);

        source.NextCheckAt.Should().BeNull();
    }

    [Fact]
    public async Task AMissingSource_IsFailed_WithoutSnapshots()
    {
        var result = await Checker().CheckAsync(Guid.NewGuid(), SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("Source not found.");
        _snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task VeryLongText_IsCut()
    {
        var source = AddSource();
        _connector.Returns(ConnectorFetch.Content(new string('x', SourceChecker.MaxTextChars + 10), "text/plain"));

        await Checker().CheckAsync(source.Id, SourceCheckReason.Schedule);

        _snapshots.Snapshots.Single().Text.Should().EndWith("[... truncated ...]")
            .And.HaveLength(SourceChecker.MaxTextChars + "\n\n[... truncated ...]".Length);
    }

    [Fact]
    public async Task Shutdown_PropagatesAsACancellation_AndRecordsNothing()
    {
        var source = AddSource();
        using var stopping = new CancellationTokenSource();
        var checker = new SourceChecker(_sources, _snapshots, new FakeConnectorFactory(new CancelledConnector(stopping)),
            _projects, _workspaces, new ReadabilityLog(), Options.Create(new SourcesOptions()), _time,
            NullLogger<SourceChecker>.Instance);

        var act = () => checker.CheckAsync(source.Id, SourceCheckReason.Schedule, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _snapshots.Snapshots.Should().BeEmpty();
    }

    /// <summary>Cancels the caller's token mid-fetch, as a stopping worker would.</summary>
    private sealed class CancelledConnector(CancellationTokenSource stopping) : ISourceConnector
    {
        public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
        {
            await stopping.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return ConnectorFetch.Unmodified();
        }

        public Task<HealthStatus> CheckHealthAsync(Source source, CancellationToken cancellationToken) =>
            Task.FromResult(HealthStatus.Healthy);
    }
}
