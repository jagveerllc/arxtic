using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Sources;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// CheckSource jobs, run by the real job processor: a check whose snapshot a reader hasn't seen marks it (and gives Add
/// new items sections its new items), whether the check found the change or a retry finds it again; a snapshot the
/// readers have seen, or a failed check, changes no section; a Busy check is queued again a minute later without
/// using up an attempt or recording an error.
/// </summary>
public sealed class CheckSourceJobTests
{
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly LiveSectionStore _store = new();
    private readonly InMemoryJobRepository _jobs = new();
    private readonly ScriptedSourceChecker _checker = new();
    private readonly Project _project = new("Roadmap", Guid.NewGuid(), Guid.NewGuid());
    private readonly Source _source;

    public CheckSourceJobTests()
    {
        _projects.Projects.Add(_project);
        _source = new Source(_project.Id, ConnectorType.Rss, "Changelog", """{"feedUrl":"https://example.com/feed"}""");
        _sources.Sources.Add(_source);
    }

    [Fact]
    public async Task AChangedSource_MarksTheSectionsThatReadIt_AndRecordsNewItems()
    {
        var keep = Reading(LiveSectionMode.KeepCurrent);
        var items = Reading(LiveSectionMode.AddItems);
        var disabled = Reading(LiveSectionMode.KeepCurrent, enabled: false);
        var other = SectionRhythmTests.Section(SectionRhythm.OnChange());
        _store.Sections.Add(other);
        items.MarkInputsChanged(TriggerType.UpstreamChange, DateTime.UtcNow.AddMinutes(-3), TimeSpan.Zero); // an earlier change waits
        _checker.Returns(id => Changed(id, new SourceItem("v2", "Version 2", "https://example.com/v2", DateTimeOffset.UtcNow, null),
            new SourceItem("v1", "Version 1", "https://example.com/v1", null, null)));

        var job = await RunOnceAsync(TriggerType.Schedule);

        job.Status.Should().Be(UpdateJobStatus.Done);
        _checker.Checks.Should().Equal((_source.Id, SourceCheckReason.Schedule));
        keep.InputsChangedAt.Should().NotBeNull();
        keep.InputsChangedBy.Should().Be(TriggerType.SourceChange);
        items.InputsChangedAt.Should().BeBefore(DateTime.UtcNow.AddMinutes(-2), "the first pending change sets the time");
        disabled.InputsChangedAt.Should().BeNull();
        other.InputsChangedAt.Should().BeNull();
        _store.Items.Where(i => i.SectionId == items.Id).Select(i => (i.ItemKey, i.State)).Should()
            .BeEquivalentTo([("v2", SectionItemState.Pending), ("v1", SectionItemState.Pending)]);
        _store.Items.Should().NotContain(i => i.SectionId == keep.Id, "only Add new items sections keep items");

        // The same items again (a later check that lists them too) aren't added twice.
        _checker.Always(id => Changed(id, new SourceItem("v2", "Version 2", null, null, null)));
        await RunOnceAsync(TriggerType.Schedule);
        _store.Items.Count(i => i.SectionId == items.Id).Should().Be(2);
    }

    [Theory]
    [InlineData(SourceCheckOutcome.Unchanged)]
    [InlineData(SourceCheckOutcome.Failed)]
    public async Task AnUnchangedOrFailedCheck_ChangesNoSection(SourceCheckOutcome outcome)
    {
        var seen = Snapshot("Version 1", "v1");
        var section = Reading(LiveSectionMode.KeepCurrent, seen: seen);
        _checker.Returns(id => outcome == SourceCheckOutcome.Failed
            ? new SourceCheckResult(id, null, outcome, null, [], "404")
            : new SourceCheckResult(id, seen.Id, outcome, seen.ContentHash, [], null));

        var job = await RunOnceAsync(TriggerType.Manual);

        job.Status.Should().Be(UpdateJobStatus.Done, "the checker recorded the failure; retrying wouldn't help");
        section.InputsChangedAt.Should().BeNull();
        _checker.Checks.Single().Reason.Should().Be(SourceCheckReason.Manual);
    }

    [Fact]
    public async Task AnUnchangedCheck_StillMarksReadersThatHaventSeenItsSnapshot_AsARetryAfterAFailureWould()
    {
        var before = Snapshot("Version 1", "v1");
        var keep = Reading(LiveSectionMode.KeepCurrent, seen: before);
        var items = Reading(LiveSectionMode.AddItems, seen: before);
        // A check stored this snapshot, then failed before it marked anyone.
        var stored = Snapshot("Version 1, Version 2", "v1", "v2");
        _checker.Returns(id => new SourceCheckResult(id, stored.Id, SourceCheckOutcome.Unchanged, stored.ContentHash, [], null));

        await RunOnceAsync(TriggerType.Schedule);

        keep.InputsChangedBy.Should().Be(TriggerType.SourceChange);
        items.InputsChangedBy.Should().Be(TriggerType.SourceChange);
        _store.Items.Where(i => i.SectionId == items.Id).Select(i => (i.ItemKey, i.Title, i.State)).Should()
            .Equal([("v2", "Item v2", SectionItemState.Pending)], "only what the section's last snapshot didn't list is new to it, as the snapshot describes it");
        keep.Inputs.Single().LastSeenSnapshotId.Should().Be(stored.Id);

        // Once seen, the same snapshot marks nobody.
        keep.TakePendingInputs();
        items.TakePendingInputs();
        _checker.Always(id => new SourceCheckResult(id, stored.Id, SourceCheckOutcome.Unchanged, stored.ContentHash, [], null));
        await RunOnceAsync(TriggerType.Schedule);
        keep.InputsChangedAt.Should().BeNull();
        items.InputsChangedAt.Should().BeNull();
        _store.Items.Count(i => i.SectionId == items.Id).Should().Be(1);
    }

    [Fact]
    public async Task ABusyCheck_IsQueuedAgainShortly_WithoutUsingAnAttempt()
    {
        Reading(LiveSectionMode.KeepCurrent);
        _checker.Returns(id => new SourceCheckResult(id, null, SourceCheckOutcome.Busy, null, [], "Every extraction slot is taken."));

        var job = await RunOnceAsync(TriggerType.Schedule);

        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.AttemptCount.Should().Be(0);
        job.ErrorMessage.Should().BeNull();
        job.Phase.Should().BeNull();
        job.ScheduledFor.Should().BeCloseTo(DateTime.UtcNow + CheckSourceJobHandler.BusyDelay, TimeSpan.FromSeconds(10));

        // Busy any number of times never fails the job.
        for (var i = 0; i < 5; i++)
        {
            TestJobs.MakeDue(job);
            await ProcessAsync();
        }
        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.AttemptCount.Should().Be(0);

        _checker.Always(id => new SourceCheckResult(id, null, SourceCheckOutcome.Unchanged, "h", [], null));
        TestJobs.MakeDue(job);
        await ProcessAsync();
        job.Status.Should().Be(UpdateJobStatus.Done);
        job.Postponements.Should().Be(6);
    }

    [Fact]
    public async Task AFailingCheck_IsRetried_ThenFails()
    {
        var handler = Handler(new ThrowingChecker());
        var job = new UpdateJob(JobKind.CheckSource, _source.Id, TriggerType.Schedule, DateTime.UtcNow.AddSeconds(-1));
        _jobs.Jobs.Add(job);

        await ProcessAsync(handler);
        job.Status.Should().Be(UpdateJobStatus.Queued);
        job.AttemptCount.Should().Be(1);
        job.ErrorMessage.Should().Be("database down");
        job.ScheduledFor.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task TheJobsWorkspace_IsTheSourcesProjects()
    {
        var job = new UpdateJob(JobKind.CheckSource, _source.Id, TriggerType.Schedule, DateTime.UtcNow);

        (await Handler().GetWorkspaceIdAsync(job, default)).Should().Be(_project.WorkspaceId);
        (await Handler().GetWorkspaceIdAsync(new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow), default))
            .Should().BeNull();
        Handler().CanRun(new UpdateJob(JobKind.RunSection, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow)).Should().BeFalse();
    }

    private LiveSection Reading(LiveSectionMode mode, bool enabled = true, SourceSnapshot? seen = null)
    {
        var section = SectionRhythmTests.Section(SectionRhythm.OnChange(), mode, "");
        section.SetInputs([new(SectionInputKind.Source, _source.Id, enabled, seen?.Id)], DateTime.UtcNow);
        _store.Sections.Add(section);
        return section;
    }

    /// <summary>A successful snapshot of the source, as a check stores it, listing items with these keys.</summary>
    private SourceSnapshot Snapshot(string text, params string[] keys) =>
        Snapshot(text, keys.Select(k => new SourceItem(k, $"Item {k}", $"https://example.com/{k}", null, null)).ToArray());

    private SourceSnapshot Snapshot(string text, params SourceItem[] items)
    {
        var snapshot = SourceSnapshot.Succeeded(_source.Id, DateTime.UtcNow, text, Guid.NewGuid().ToString("N"), null,
            items.Select(i => i.Key).ToList(), null, null, items.Select(i => new SourceSnapshotItem(i.Key, i.Title, i.Url, i.PublishedAt, i.Text)).ToList());
        _snapshots.Snapshots.Add(snapshot);
        return snapshot;
    }

    /// <summary>A check that found new content: its snapshot lists the items.</summary>
    private SourceCheckResult Changed(Guid id, params SourceItem[] items) =>
        new(id, Snapshot("feed", items).Id, SourceCheckOutcome.Changed, "hash", items, null);

    private async Task<UpdateJob> RunOnceAsync(TriggerType trigger)
    {
        var job = await _jobs.EnqueueAsync(new UpdateJob(JobKind.CheckSource, _source.Id, trigger, DateTime.UtcNow.AddSeconds(-1)));
        await ProcessAsync();
        return job;
    }

    private CheckSourceJobHandler Handler(ISourceChecker? checker = null) => new(
        checker ?? _checker,
        new SectionChanges(new InMemoryLiveSectionRepository(_store), _snapshots, Options.Create(new LiveSectionsOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SectionChanges>.Instance),
        _sources, _projects, _jobs, Microsoft.Extensions.Logging.Abstractions.NullLogger<CheckSourceJobHandler>.Instance);

    private async Task ProcessAsync(IJobHandler? handler = null)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IUpdateJobRepository>(_jobs)
            .AddSingleton(handler ?? Handler())
            .BuildServiceProvider();
        var processor = new JobProcessorService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkerOptions()),
            services.GetRequiredService<ILogger<JobProcessorService>>());
        await processor.ProcessCycleAsync(CancellationToken.None);
    }

    private sealed class ThrowingChecker : ISourceChecker
    {
        public Task<SourceCheckResult> CheckAsync(Guid sourceId, SourceCheckReason reason, CancellationToken ct = default) =>
            throw new InvalidOperationException("database down");
    }
}
