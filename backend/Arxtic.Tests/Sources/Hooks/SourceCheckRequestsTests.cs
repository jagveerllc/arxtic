using Arxtic.Application.Connectors;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Hooks;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources.Hooks;

/// <summary>
/// CONTRACTS C32: a check request's rules in order (NotRead, BackingOff, Merged, AfterRunning, Queued), and
/// <c>HookPendingAt</c>, so a hook during a running check brings exactly one more check. Only CheckSource jobs are
/// ever queued: a hook never leads to a section run directly.
/// </summary>
public sealed class SourceCheckRequestsTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly LiveSectionStore _store = new();
    private readonly InMemoryJobRepository _jobs = new();
    private readonly Project _project;
    private readonly Document _document;

    public SourceCheckRequestsTests()
    {
        _store.Documents = _documents;
        _store.Sources = _sources;
        _store.Projects = _projects;
        _store.Workspaces = _workspaces;
        _store.Jobs = _jobs;
        var workspace = _workspaces.AddTeam("Acme", Guid.NewGuid());
        _project = new Project("Roadmap", workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(_project);
        _document = new Document(workspace.Id, _project.Id, "Brief", Guid.NewGuid());
        _documents.Documents.Add(_document);
    }

    private SourceCheckRequests Requests(IUpdateJobRepository? jobs = null) =>
        new(_sources, new InMemoryLiveSectionRepository(_store), jobs ?? _jobs, Options.Create(new SourceHooksOptions()),
            Options.Create(new WorkerOptions()), _time, NullLogger<SourceCheckRequests>.Instance);

    private Task<CheckRequestResult> Hook(Source source) => Requests().RequestAsync(source.Id, TriggerType.Webhook, null, default);

    private Source AddSource(bool read = true, DateTime? lastFetched = null)
    {
        var source = new Source(_project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""", CheckInterval.Daily);
        if (lastFetched is { } at)
            source.RecordCheck(at, error: null, changed: false, TimeSpan.FromDays(1));
        _sources.Sources.Add(source);
        if (read)
        {
            var section = new LiveSection(_document.Id, _document.WorkspaceId, "S", "Keep", LiveSectionMode.KeepCurrent,
                ChangesMode.AskFirst, SectionRhythm.OnChange(), AddPosition.Top, Guid.NewGuid(), Start.UtcDateTime, Start.UtcDateTime);
            section.SetInputs([new(SectionInputKind.Source, source.Id)], Start.UtcDateTime);
            _store.Sections.Add(section);
        }
        return source;
    }

    private UpdateJob Running(Source source)
    {
        var job = new UpdateJob(JobKind.CheckSource, source.Id, TriggerType.Schedule, Start.UtcDateTime);
        job.Claim("worker");
        _jobs.Jobs.Add(job);
        return job;
    }

    [Fact]
    public async Task ASourceNoActiveSectionReads_IsNotChecked_ByAHook_ButIsByCheckNow()
    {
        var source = AddSource(read: false);

        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.NotRead);
        _jobs.Jobs.Should().BeEmpty();

        var manual = await Requests().RequestAsync(source.Id, TriggerType.Manual, Guid.NewGuid(), default);
        manual.Outcome.Should().Be(CheckRequestOutcome.Queued);
        _jobs.Jobs.Should().ContainSingle(j => j.Trigger == TriggerType.Manual);
    }

    [Fact]
    public async Task ASectionInTheTrash_DoesntCount()
    {
        var source = AddSource();
        _document.MoveToTrash(DateTime.UtcNow);

        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.NotRead);
    }

    [Fact]
    public async Task ASourceWhoseLastCheckFailed_BacksOff_ForHooksOnly()
    {
        var source = AddSource();
        var failed = new UpdateJob(JobKind.CheckSource, source.Id, TriggerType.Schedule, Start.UtcDateTime);
        failed.Claim("worker");
        failed.MarkFailed("unreachable");
        _jobs.Jobs.Add(failed);
        // MarkFailed stamps the real clock; the requests' clock is within 15 minutes of it.
        _time.Now = DateTimeOffset.UtcNow.AddMinutes(10);

        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.BackingOff);
        (await Requests().RequestAsync(source.Id, TriggerType.Manual, null, default)).Outcome.Should().Be(CheckRequestOutcome.Queued);

        _time.Now = DateTimeOffset.UtcNow.AddMinutes(16);
        _jobs.Jobs.RemoveAll(j => j.Status == UpdateJobStatus.Queued);
        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.Queued);
    }

    [Fact]
    public async Task AHook_QueuesACheck_NoSoonerThanTheGapAfterTheLastOne()
    {
        var source = AddSource(lastFetched: Start.UtcDateTime.AddSeconds(-10));

        var result = await Hook(source);

        result.Outcome.Should().Be(CheckRequestOutcome.Queued);
        var job = _jobs.Jobs.Should().ContainSingle().Subject;
        (job.Kind, job.TargetId, job.Trigger, (Guid?)job.Id).Should().Be((JobKind.CheckSource, source.Id, TriggerType.Webhook, result.JobId));
        job.ScheduledFor.Should().Be(Start.UtcDateTime.AddSeconds(20), "Sources:Hooks:MinSecondsBetweenChecks is 30");

        var stale = AddSource(lastFetched: Start.UtcDateTime.AddHours(-1));
        await Hook(stale);
        _jobs.Jobs.Single(j => j.TargetId == stale.Id).ScheduledFor.Should().Be(Start.UtcDateTime);
    }

    [Fact]
    public async Task AHookDuringAQueuedCheck_MergesIntoIt()
    {
        var source = AddSource();
        var first = await Hook(source);

        var second = await Hook(source);

        second.Should().Be(new CheckRequestResult(CheckRequestOutcome.Merged, first.JobId));
        _jobs.Jobs.Should().ContainSingle();
    }

    [Fact]
    public async Task AHookMergedIntoAScheduledCheck_MarksTheSource_SoThatCheckKnowsAChangeWasReported()
    {
        var source = AddSource();
        var scheduled = await Requests().RequestAsync(source.Id, TriggerType.Schedule, null, default);
        source.HookPendingAt.Should().BeNull();

        var merged = await Hook(source);

        merged.Should().Be(new CheckRequestResult(CheckRequestOutcome.Merged, scheduled.JobId));
        _sources.PendingHooks.Should().Equal(new Dictionary<Guid, DateTime> { [source.Id] = Start.UtcDateTime });
        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.Merged);
    }

    [Fact]
    public async Task AHookDuringARunningCheck_IsRemembered_AndBringsOneMoreCheck()
    {
        var source = AddSource();
        var running = Running(source);

        var result = await Hook(source);

        result.Should().Be(new CheckRequestResult(CheckRequestOutcome.AfterRunning, running.Id));
        _sources.PendingHooks.Should().ContainKey(source.Id);
        _jobs.Jobs.Should().ContainSingle("nothing is queued beside a running check");
    }

    [Fact]
    public async Task AQueuedCheckAWorkerClaimsMeanwhile_CountsAsRunning()
    {
        var source = AddSource();
        var running = Running(source);
        var racing = new ClaimedMeanwhile(_jobs);

        var result = await Requests(racing).RequestAsync(source.Id, TriggerType.Webhook, null, default);

        result.Should().Be(new CheckRequestResult(CheckRequestOutcome.AfterRunning, running.Id));
        _sources.PendingHooks.Should().ContainKey(source.Id);
    }

    [Fact]
    public async Task FiftyHooksInASecond_GiveAtMostTwoChecks()
    {
        var source = AddSource();
        var running = Running(source);
        for (var i = 0; i < 25; i++)
        {
            await Hook(source);
            _time.Advance(TimeSpan.FromMilliseconds(20));
        }

        // The running check ends: it reads the hook requests again before it records.
        await _sources.ReloadAsync(source);
        source.RecordCheck(Start.UtcDateTime, error: null, changed: true, TimeSpan.FromDays(1));
        running.MarkDone();
        source.NextCheckAt.Should().NotBeNull().And.Subject.Should().BeOnOrBefore(Start.UtcDateTime, "the source is due again at once");

        await SourceSweep().SweepAsync(default);
        for (var i = 0; i < 25; i++)
        {
            await Hook(source);
            _time.Advance(TimeSpan.FromMilliseconds(20));
        }

        _jobs.Of(JobKind.CheckSource, source.Id).Should().HaveCount(2);
        _jobs.Jobs.Should().OnlyContain(j => j.Kind == JobKind.CheckSource, "a hook never queues a section run");
    }

    [Fact]
    public async Task AHookAfterTheCheckLastReadTheSource_IsCaughtByTheSweep()
    {
        var source = AddSource();
        var running = Running(source);
        var startedAt = Start.UtcDateTime;

        await _sources.ReloadAsync(source);
        source.RecordCheck(startedAt, error: null, changed: false, TimeSpan.FromDays(1));
        // The hook arrives after the check re-read the source and before its job ended.
        _time.Advance(TimeSpan.FromSeconds(1));
        (await Hook(source)).Outcome.Should().Be(CheckRequestOutcome.AfterRunning);
        running.MarkDone();
        source.NextCheckAt.Should().Be(startedAt.AddDays(1), "the check never saw that hook");

        _time.Advance(TimeSpan.FromSeconds(1));
        await SourceSweep().SweepAsync(default);

        _jobs.Of(JobKind.CheckSource, source.Id).Should().HaveCount(2, "the sweep queues the hook's check anyway");
    }

    [Fact]
    public async Task ACheck_SeesAHookThatArrivedWhileItFetched()
    {
        var source = AddSource();
        var connector = new HookDuringFetch(() => _sources.MarkHookPendingAsync(source.Id, _time.GetUtcNow().UtcDateTime.AddSeconds(5)));
        var checker = new SourceChecker(_sources, new InMemorySourceSnapshotRepository(), new FakeConnectorFactory(connector), _projects,
            _workspaces, new ReadabilityLog(), Options.Create(new SourcesOptions()), _time, NullLogger<SourceChecker>.Instance);

        var result = await checker.CheckAsync(source.Id, SourceCheckReason.Schedule);

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        source.NextCheckAt.Should().Be(Start.UtcDateTime, "a hook during the fetch leaves the source due at once");
        source.HookPendingAt.Should().BeAfter(source.LastFetchedAtUtc!.Value, "so the next check knows a hook reported a change");
    }

    [Fact]
    public async Task ACheck_IgnoresAHookFromBeforeItStarted()
    {
        var source = AddSource();
        await _sources.MarkHookPendingAsync(source.Id, Start.UtcDateTime.AddSeconds(-5));
        var checker = new SourceChecker(_sources, new InMemorySourceSnapshotRepository(),
            new FakeConnectorFactory(new ScriptedConnector().Returns(ConnectorFetch.Content("text", "text/plain", null))), _projects,
            _workspaces, new ReadabilityLog(), Options.Create(new SourcesOptions()), _time, NullLogger<SourceChecker>.Instance);

        await checker.CheckAsync(source.Id, SourceCheckReason.Schedule);

        source.NextCheckAt.Should().Be(Start.UtcDateTime.AddDays(1));
    }

    private SourceCheckSweep SourceSweep() => new(
        new InMemoryLiveSectionRepository(_store), _jobs, Options.Create(new WorkerOptions()), _time, NullLogger<SourceCheckSweep>.Instance);

    /// <summary>A connector that lets a hook arrive while it fetches.</summary>
    private sealed class HookDuringFetch(Func<Task> hook) : ISourceConnector
    {
        public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
        {
            await hook();
            return ConnectorFetch.Content("new text", "text/plain", null);
        }

        public Task<HealthStatus> CheckHealthAsync(Source source, CancellationToken cancellationToken) => Task.FromResult(HealthStatus.Healthy);

        public string? ValidateConfig(string? connectionConfig) => null;
    }

    /// <summary>Jobs where the queued check was claimed between the request's look and its enqueue.</summary>
    private sealed class ClaimedMeanwhile(InMemoryJobRepository jobs) : IUpdateJobRepository
    {
        public Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) =>
            Task.FromResult<UpdateJob?>(null);
        public Task<UpdateJob> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken = default, bool merge = true) => jobs.EnqueueAsync(job, cancellationToken, merge);
        public Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default) => jobs.ClaimNextJobAsync(lockId, lane, cancellationToken);
        public Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => jobs.GetByIdAsync(id, cancellationToken);
        public Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) => jobs.GetLatestAsync(kind, targetId, cancellationToken);
        public Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) => jobs.ListStuckRunningAsync(startedBeforeUtc, cancellationToken);
        public Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default) => jobs.DeleteByTargetAsync(targetId, cancellationToken);
        public Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default) => jobs.PruneFinishedAsync(createdBeforeUtc, cancellationToken);
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => jobs.SaveChangesAsync(cancellationToken);
    }
}
