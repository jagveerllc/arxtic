using Arxtic.Application.Documents.Docx;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline.Sweeps;
using Arxtic.Application.Sources;
using Arxtic.Application.Usage;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Pipeline;

/// <summary>
/// The scheduled sweeps: source checks only for sources an Active section reads in a live document; section runs
/// when their rhythm says so; detaching and re-attaching sections against the stored projections; daily pruning.
/// </summary>
public sealed class SweepTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 9, 5, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(Start);
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemoryDocumentRepository _documents = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly LiveSectionStore _store = new();
    private readonly InMemoryJobRepository _jobs = new();
    private readonly InMemoryModelCallCounter _calls = new();
    private readonly LiveSectionsOptions _live = new();
    private readonly Workspace _workspace;
    private readonly Project _project;
    private readonly Document _document;

    public SweepTests()
    {
        _store.Documents = _documents;
        _store.Sources = _sources;
        _store.Projects = _projects;
        _store.Workspaces = _workspaces;
        _store.Jobs = _jobs;
        _workspace = _workspaces.AddTeam("Acme", Guid.NewGuid());
        _project = new Project("Roadmap", _workspace.Id, Guid.NewGuid());
        _projects.Projects.Add(_project);
        _document = AddDocument(_project);
    }

    // ---- source checks ----

    [Fact]
    public async Task SourceChecks_AreQueuedOnlyForDueSourcesThatAnActiveSectionInALiveDocumentReads()
    {
        // New sources are due at once, by the real clock.
        _time.Now = DateTimeOffset.UtcNow.AddSeconds(1);
        var used = AddSource();
        var unused = AddSource();
        var notDue = AddSource();
        notDue.RecordCheck(DateTime.UtcNow, error: null, changed: false, TimeSpan.FromHours(1));
        var paused = AddSource();
        var trashed = AddSource();
        var archived = AddSource();
        Reads(used);
        Reads(notDue);
        Reads(paused).Pause(Start.UtcDateTime);
        var trashedDoc = AddDocument(_project);
        trashedDoc.MoveToTrash(DateTime.UtcNow);
        Reads(trashed, trashedDoc);
        var archivedProject = new Project("Old", _workspace.Id, Guid.NewGuid());
        archivedProject.Archive();
        _projects.Projects.Add(archivedProject);
        Reads(archived, AddDocument(archivedProject));

        await SourceSweep().SweepAsync(default);

        _jobs.Jobs.Should().ContainSingle();
        var job = _jobs.Jobs.Single();
        (job.Kind, job.TargetId, job.Trigger).Should().Be((JobKind.CheckSource, used.Id, TriggerType.Schedule));
        _ = unused;

        await SourceSweep().SweepAsync(default);
        _jobs.Jobs.Should().ContainSingle("a queued check isn't queued twice");
        job.Claim("worker");
        await SourceSweep().SweepAsync(default);
        _jobs.Jobs.Should().ContainSingle("nor a running one");
    }

    [Fact]
    public async Task ASourceWhoseCheckJobFailed_WaitsTheBackoff()
    {
        _time.Now = DateTimeOffset.UtcNow.AddSeconds(1);
        var source = AddSource();
        Reads(source);
        var failed = new UpdateJob(JobKind.CheckSource, source.Id, TriggerType.Schedule, Start.UtcDateTime);
        failed.Claim("worker");
        failed.MarkFailed("database down");
        _jobs.Jobs.Add(failed);

        await SourceSweep().SweepAsync(default);
        _jobs.Jobs.Should().ContainSingle();

        // Failed at the real clock's now; the sweep's clock moves past the 15 minutes.
        _time.Now = DateTimeOffset.UtcNow.AddMinutes(16);
        await SourceSweep().SweepAsync(default);
        _jobs.Jobs.Should().HaveCount(2);
    }

    // ---- rhythms ----

    [Fact]
    public async Task OnChangeSections_RunOnceTheDebounceHasPassed()
    {
        var waiting = Pending(SectionRhythm.OnChange(), changedAgo: TimeSpan.FromSeconds(90));
        var due = Pending(SectionRhythm.OnChange(), changedAgo: TimeSpan.FromSeconds(121), reason: TriggerType.UpstreamChange);

        await RhythmSweep(ai: true).SweepAsync(default);

        var job = _jobs.Jobs.Should().ContainSingle().Subject;
        (job.Kind, job.TargetId, job.Trigger).Should().Be((JobKind.RunSection, due.Id, TriggerType.UpstreamChange));
        _ = waiting;

        await RhythmSweep(ai: true).SweepAsync(default);
        _jobs.Jobs.Should().ContainSingle("a queued run isn't queued twice");
    }

    [Fact]
    public async Task DailySections_RunAtTheirSlotInTheirTimeZone()
    {
        // 09:00 in Berlin is 08:00Z in November; the sweep's clock is 09:05Z.
        var berlin = Pending(new SectionRhythm(RhythmKind.Daily, new TimeOnly(9, 0), null, "Europe/Berlin"), changedAgo: TimeSpan.FromHours(3));
        var newYork = Pending(new SectionRhythm(RhythmKind.Daily, new TimeOnly(9, 0), null, "America/New_York"), changedAgo: TimeSpan.FromHours(3));
        var afterSlot = Pending(new SectionRhythm(RhythmKind.Daily, new TimeOnly(9, 0), null, "Europe/Berlin"), changedAgo: TimeSpan.FromMinutes(30));

        await RhythmSweep(ai: true).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().Equal(berlin.Id);
        _jobs.Jobs.Single().Trigger.Should().Be(TriggerType.Schedule);

        _time.Now = new DateTimeOffset(2026, 11, 4, 14, 0, 0, TimeSpan.Zero); // 09:00 in New York
        await RhythmSweep(ai: true).SweepAsync(default);
        _jobs.Jobs.Select(j => j.TargetId).Should().BeEquivalentTo([berlin.Id, newYork.Id]);
        _ = afterSlot;
    }

    [Fact]
    public async Task RunsThatNeedTheModel_WaitWhileAiIsUnavailable_OthersDont()
    {
        var keep = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        var watch = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5), mode: LiveSectionMode.Watch);
        var builtIn = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5), mode: LiveSectionMode.AddItems, instruction: "");

        await RhythmSweep(ai: false).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().BeEquivalentTo([watch.Id, builtIn.Id]);
        keep.InputsChangedAt.Should().NotBeNull("it still waits for AI");

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.NoFeatures);
        await RhythmSweep(ai: true).SweepAsync(default);
        _jobs.Jobs.Should().HaveCount(2, "the plan lacks ai");

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Everything);
        await RhythmSweep(ai: true).SweepAsync(default);
        _jobs.Jobs.Select(j => j.TargetId).Should().Contain(keep.Id);
    }

    [Fact]
    public async Task AtTheWorkspacesDailyCap_RunsThatNeedTheModel_Wait_OthersDont()
    {
        _live.MaxModelCallsPerWorkspacePerDay = 1;
        var keep = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        var watch = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5), mode: LiveSectionMode.Watch);
        await _calls.AddAsync(_workspace.Id, ModelCaller.LiveSections, DateOnly.FromDateTime(Start.UtcDateTime), default);

        await RhythmSweep(ai: true).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().Equal(watch.Id);
        keep.InputsChangedAt.Should().NotBeNull("it waits for the next day");

        _live.MaxModelCallsPerWorkspacePerDay = 2;
        await RhythmSweep(ai: true).SweepAsync(default);
        _jobs.Jobs.Select(j => j.TargetId).Should().Contain(keep.Id, "below the cap it runs");
    }

    [Fact]
    public async Task WhereUsageIsUnlimited_TheDailyCapStopsNothing()
    {
        _live.MaxModelCallsPerWorkspacePerDay = 1;
        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.UnlimitedUsage);
        var keep = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        await _calls.AddAsync(_workspace.Id, ModelCaller.LiveSections, DateOnly.FromDateTime(Start.UtcDateTime), default);

        await RhythmSweep(ai: true).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().Contain(keep.Id);
    }

    [Fact]
    public async Task ThousandsOfSectionsThatCantRun_DontHideOneThatCan()
    {
        // 5,000 Keep current sections wait for AI, and are due long before the Watch section, which needs no model.
        for (var i = 0; i < 5000; i++)
            Pending(SectionRhythm.OnChange(), TimeSpan.FromDays(30) - TimeSpan.FromSeconds(i));
        var watch = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(10), mode: LiveSectionMode.Watch, instruction: "");

        await RhythmSweep(ai: false).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().Equal(watch.Id);
    }

    [Fact]
    public async Task ASettingsChange_QueuesItsRunForTheEditor_AndAWatchSectionsNeedsNoAi()
    {
        var editor = Guid.NewGuid();
        var watch = NewSection(_document, SectionRhythm.OnChange(), LiveSectionMode.Watch, "Watch pricing", Start.UtcDateTime);
        watch.MarkInputsChanged(TriggerType.SettingsChange, Start.UtcDateTime.AddMinutes(-10), TimeSpan.FromMinutes(2), editor);
        watch.MarkInputsChanged(TriggerType.SourceChange, Start.UtcDateTime.AddMinutes(-5), TimeSpan.FromMinutes(2));
        var keep = NewSection(_document, SectionRhythm.OnChange(), LiveSectionMode.KeepCurrent, "Prices", Start.UtcDateTime);
        keep.MarkInputsChanged(TriggerType.SettingsChange, Start.UtcDateTime.AddMinutes(-10), TimeSpan.FromMinutes(2), editor);

        await RhythmSweep(ai: false).SweepAsync(default);

        var job = _jobs.Jobs.Should().ContainSingle("the Watch section needs no model; the Keep current one waits for AI").Subject;
        (job.TargetId, job.Trigger).Should().Be((watch.Id, TriggerType.SourceChange), "its source changed after the settings");

        await RhythmSweep(ai: true).SweepAsync(default);
        var run = _jobs.Jobs.Single(j => j.TargetId == keep.Id);
        (run.Trigger, run.RequestedByUserId).Should().Be((TriggerType.SettingsChange, editor), "it is charged to the editor");
    }

    [Fact]
    public async Task ASweepDoesntBringARetryOrAPostponementForward()
    {
        var section = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        var job = new UpdateJob(JobKind.RunSection, section.Id, TriggerType.SourceChange, DateTime.UtcNow);
        job.Claim("worker");
        job.ScheduleRetry("transient").Should().BeTrue();
        var retryAt = job.ScheduledFor;
        _jobs.Jobs.Add(job);

        job.MergeRequest(TriggerType.SourceChange, DateTime.UtcNow, null);
        job.ScheduledFor.Should().Be(retryAt);
        job.MergeRequest(TriggerType.Manual, DateTime.UtcNow, Guid.NewGuid());
        job.ScheduledFor.Should().Be(retryAt, "not even Update now cancels a retry's backoff");
        job.Trigger.Should().Be(TriggerType.Manual, "but it takes the run over");

        var postponed = new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow);
        postponed.Claim("worker");
        postponed.Postpone(DateTime.UtcNow.AddMinutes(1));
        var until = postponed.ScheduledFor;
        postponed.MergeRequest(TriggerType.Manual, DateTime.UtcNow, null);
        postponed.ScheduledFor.Should().Be(until, "a Busy delay holds");

        var fresh = new UpdateJob(JobKind.RunSection, Guid.NewGuid(), TriggerType.SourceChange, DateTime.UtcNow.AddMinutes(2));
        fresh.MergeRequest(TriggerType.Schedule, DateTime.UtcNow, null);
        fresh.ScheduledFor.Should().BeAfter(DateTime.UtcNow.AddMinutes(1), "only a manual request brings a job forward");
        fresh.MergeRequest(TriggerType.Manual, DateTime.UtcNow, null);
        fresh.ScheduledFor.Should().BeBefore(DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task OneBadSection_DoesntStopTheSweep()
    {
        var bad = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(10));
        var good = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        var throwing = new ThrowingJobs(_jobs, bad.Id);

        await new SectionRhythmSweep(new InMemoryLiveSectionRepository(_store), throwing, _workspaces, ModelCalls(),
            Options.Create(new AiOptions { Provider = AiProvider.OpenAI }), Options.Create(new WorkerOptions()), _time,
            NullLogger<SectionRhythmSweep>.Instance).SweepAsync(default);

        _jobs.Jobs.Select(j => j.TargetId).Should().Equal(good.Id);
    }

    [Fact]
    public async Task ADeletedWorkspacesSections_DontRun()
    {
        var gone = _workspaces.AddTeam("Gone", Guid.NewGuid());
        var project = new Project("Old", gone.Id, Guid.NewGuid());
        _projects.Projects.Add(project);
        var section = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5), document: AddDocument(project));
        gone.MarkDeleted(DateTime.UtcNow);

        await RhythmSweep(ai: true).SweepAsync(default);

        _jobs.Jobs.Should().NotContain(j => j.TargetId == section.Id);
    }

    [Fact]
    public async Task SectionsInTrashedDocuments_OrWhoseRunFailedRecently_Wait()
    {
        var trashedDoc = AddDocument(_project);
        trashedDoc.MoveToTrash(DateTime.UtcNow);
        Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5), document: trashedDoc);
        var failing = Pending(SectionRhythm.OnChange(), TimeSpan.FromMinutes(5));
        var failed = new UpdateJob(JobKind.RunSection, failing.Id, TriggerType.SourceChange, DateTime.UtcNow);
        failed.Claim("worker");
        failed.MarkFailed("The model timed out.");
        _jobs.Jobs.Add(failed);

        await RhythmSweep(ai: true).SweepAsync(default);

        _jobs.Jobs.Should().ContainSingle();
    }

    // ---- placement ----

    [Fact]
    public async Task Placement_DetachesSectionsWhoseNodeIsGone_AndAttachesThemWhenItComesBack()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var kept = Placed(placedAgo: TimeSpan.FromHours(1));
        var deleted = Placed(placedAgo: TimeSpan.FromHours(1));
        var justPlaced = Placed(placedAgo: TimeSpan.FromSeconds(1));
        collab.Seed(_document.Id, $"[section:{kept.Id}]", "kept", "[/section]");

        await PlacementSweep().SweepAsync(default);

        kept.Status.Should().Be(LiveSectionStatus.Active);
        deleted.Status.Should().Be(LiveSectionStatus.Detached);
        justPlaced.Status.Should().Be(LiveSectionStatus.Active, "a projection stored before its placement says nothing about it");

        collab.Seed(_document.Id, $"[section:{kept.Id}]", "kept", "[/section]", $"[section:{deleted.Id}]", "back", "[/section]");
        await PlacementSweep().SweepAsync(default);
        deleted.Status.Should().Be(LiveSectionStatus.Active);
        deleted.DetachedAt.Should().BeNull();
    }

    [Fact]
    public async Task ASectionThatIsntPlaced_IsPlacedWhenItsNodeArrives_OrDetachedIfItDoesnt_UntilItsNodeSyncsLate()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var arriving = Unplaced(createdAgo: TimeSpan.FromMinutes(1));
        var waiting = Unplaced(createdAgo: TimeSpan.FromMinutes(5));
        var offline = Unplaced(createdAgo: TimeSpan.FromMinutes(11));
        offline.SetInputs([new SectionInputSpec(SectionInputKind.Source, Guid.NewGuid())], Start.UtcDateTime);
        collab.Seed(_document.Id, "intro", $"[section:{arriving.Id}]", "x", "[/section]");

        await PlacementSweep().SweepAsync(default);

        arriving.PlacedAt.Should().Be(Start.UtcDateTime);
        arriving.Status.Should().Be(LiveSectionStatus.Active);
        waiting.PlacedAt.Should().BeNull();
        waiting.Status.Should().Be(LiveSectionStatus.Active);
        offline.Status.Should().Be(LiveSectionStatus.Detached, "its node didn't arrive in 10 minutes; it may still");
        _store.Sections.Should().Contain(offline);

        // The editor that inserted it was offline; its node syncs at 12 minutes.
        _time.Advance(TimeSpan.FromMinutes(1));
        collab.Seed(_document.Id, "intro", $"[section:{arriving.Id}]", "x", "[/section]", $"[section:{offline.Id}]", "y", "[/section]");
        await PlacementSweep().SweepAsync(default);

        offline.Status.Should().Be(LiveSectionStatus.Active);
        offline.PlacedAt.Should().Be(_time.GetUtcNow().UtcDateTime);
        _jobs.Of(JobKind.RunSection, offline.Id).Should().ContainSingle(j => j.Trigger == TriggerType.FirstFill,
            "the first fill gave up waiting for it, so it fills now");
    }

    [Fact]
    public async Task ASectionWhoseNodeNeverArrives_IsDeleted30DaysAfterItWasDetached()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var never = Unplaced(createdAgo: TimeSpan.FromMinutes(11));
        var gone = Placed(placedAgo: TimeSpan.FromHours(1));
        collab.Seed(_document.Id, "intro");
        await _jobs.EnqueueAsync(new UpdateJob(JobKind.RunSection, never.Id, TriggerType.FirstFill, Start.UtcDateTime));
        await PlacementSweep().SweepAsync(default);
        (never.Status, gone.Status).Should().Be((LiveSectionStatus.Detached, LiveSectionStatus.Detached));

        _time.Advance(SectionPlacementSweep.AbandonedAfter + TimeSpan.FromMinutes(1));
        await PlacementSweep().SweepAsync(default);

        _store.Sections.Should().NotContain(never, "no node referred to it for 30 days");
        _jobs.Of(JobKind.RunSection, never.Id).Should().BeEmpty();
        _store.Sections.Should().Contain(gone, "a section that was in its document stays detached, for undo");
    }

    [Fact]
    public async Task ALateNode_OverTheLimit_ComesBackPaused_WithoutAFirstFill()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var other = Placed(placedAgo: TimeSpan.FromHours(1));
        var offline = Unplaced(createdAgo: TimeSpan.FromMinutes(11));
        offline.SetInputs([new SectionInputSpec(SectionInputKind.Source, Guid.NewGuid())], Start.UtcDateTime);
        collab.Seed(_document.Id, $"[section:{other.Id}]", "a", "[/section]");
        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.LiveSections, 1));
        await PlacementSweep().SweepAsync(default);
        offline.Status.Should().Be(LiveSectionStatus.Detached);

        collab.Seed(_document.Id, $"[section:{other.Id}]", "a", "[/section]", $"[section:{offline.Id}]", "b", "[/section]");
        await PlacementSweep().SweepAsync(default);

        offline.Status.Should().Be(LiveSectionStatus.Paused, "the workspace is at its limit");
        offline.PlacedAt.Should().NotBeNull();
        _jobs.Of(JobKind.RunSection, offline.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task ANodeDeletedMomentsAfterItsPlacement_IsDetachedOnceTheMarginPasses_WithoutAnotherEdit()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var section = Placed(placedAgo: TimeSpan.FromSeconds(10));
        collab.Seed(_document.Id, "intro"); // stored 10 s after the placement, without the node, and never again

        await PlacementSweep().SweepAsync(default);
        section.Status.Should().Be(LiveSectionStatus.Active, "within the margin the stored projection may predate the placement");

        _time.Advance(SectionPlacementSweep.ProjectionMargin);
        await PlacementSweep().SweepAsync(default);
        section.Status.Should().Be(LiveSectionStatus.Detached);

        // A projection older than the placement never detaches it, however long it waits.
        var fresh = Placed(placedAgo: TimeSpan.Zero);
        _time.Advance(TimeSpan.FromHours(1));
        await PlacementSweep().SweepAsync(default);
        fresh.Status.Should().Be(LiveSectionStatus.Active);
    }

    [Fact]
    public async Task ASectionThatComesBack_AtTheWorkspacesLimit_IsPaused()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var other = Placed(placedAgo: TimeSpan.FromHours(1));
        var back = Placed(placedAgo: TimeSpan.FromHours(1));
        back.Detach(Start.UtcDateTime.AddMinutes(-30));
        collab.Seed(_document.Id, $"[section:{other.Id}]", "a", "[/section]", $"[section:{back.Id}]", "b", "[/section]");

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.LiveSections, 1));
        await PlacementSweep().SweepAsync(default);

        back.Status.Should().Be(LiveSectionStatus.Paused, "undo never fails, and the limit holds");
        back.PausedForLimit.Should().BeTrue("it is paused for the limit, not by a person");
        back.DetachedAt.Should().BeNull();
        other.Status.Should().Be(LiveSectionStatus.Active);
        other.PausedForLimit.Should().BeFalse();

        // A person pausing it keeps the reason; resuming clears it.
        back.Pause(Start.UtcDateTime);
        back.PausedForLimit.Should().BeTrue();
        back.Resume(Start.UtcDateTime);
        back.PausedForLimit.Should().BeFalse();
    }

    [Fact]
    public async Task ASectionPausedByHand_ThatComesBack_AtTheLimit_IsMarkedPausedForIt()
    {
        var collab = new LiveCollabClient { Documents = _documents, Time = _time };
        var other = Placed(placedAgo: TimeSpan.FromHours(1));
        var back = Placed(placedAgo: TimeSpan.FromHours(1));
        back.Pause(Start.UtcDateTime.AddMinutes(-40));
        back.Detach(Start.UtcDateTime.AddMinutes(-30));
        collab.Seed(_document.Id, $"[section:{other.Id}]", "a", "[/section]", $"[section:{back.Id}]", "b", "[/section]");

        TestWorkspaces.SetPlan(_workspace, TestWorkspaces.Limited(EntitlementKeys.Limits.LiveSections, 1));
        await PlacementSweep().SweepAsync(default);

        back.Status.Should().Be(LiveSectionStatus.Paused);
        back.PausedForLimit.Should().BeTrue("it is past the limit now, whoever paused it first");
    }

    // ---- pruning ----

    [Fact]
    public async Task Pruning_RunsOnceADay()
    {
        var pruner = new CountingPruner();
        var clock = new SnapshotPruneClock();
        var runs = new InMemorySectionRunRepository();
        var sweep = new SnapshotPruneSweep(pruner, _jobs, runs, new InMemoryDocumentVersionRepository(), Options.Create(new DocumentsOptions()),
            clock, _time, NullLogger<SnapshotPruneSweep>.Instance);
        var oldDone = new UpdateJob(JobKind.CheckSource, Guid.NewGuid(), TriggerType.Schedule, DateTime.UtcNow);
        oldDone.Claim("w");
        oldDone.MarkDone();
        _jobs.Jobs.Add(oldDone);

        await sweep.SweepAsync(default);
        await sweep.SweepAsync(default);
        pruner.Runs.Should().Be(1);

        _time.Advance(TimeSpan.FromHours(23));
        await sweep.SweepAsync(default);
        pruner.Runs.Should().Be(1);
        _time.Advance(TimeSpan.FromHours(1));
        await sweep.SweepAsync(default);
        pruner.Runs.Should().Be(2);
    }

    [Fact]
    public async Task Pruning_DropsOldUnnamedVersions_KeepingEachDocumentsLatestAndNamedOnes_OnlyWhenSet()
    {
        var versions = new InMemoryDocumentVersionRepository();
        var now = _time.GetUtcNow().UtcDateTime;
        var busy = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        var busyVersions = Enumerable.Range(1, 6).Select(i => versions.Add(busy, DocumentVersionReason.Auto, name: i == 1 ? "Launch" : null)).ToList();
        var quietVersion = versions.Add(quiet, DocumentVersionReason.Auto);
        foreach (var version in busyVersions.Append(quietVersion))
            versions.Age(version.Id, now.AddDays(-100));
        versions.Age(busyVersions[1].Id, now.AddDays(-10));

        SnapshotPruneSweep Sweep(DocumentsOptions options) => new(new CountingPruner(), _jobs, new InMemorySectionRunRepository(), versions,
            Options.Create(options), new SnapshotPruneClock(), _time, NullLogger<SnapshotPruneSweep>.Instance);

        await Sweep(new DocumentsOptions()).SweepAsync(default);
        versions.Versions.Should().HaveCount(7, "without a retention every version is kept");

        await Sweep(new DocumentsOptions { VersionRetentionDays = 30, VersionsKeptPerDocument = 2 }).SweepAsync(default);

        versions.Versions.Select(v => v.Version.Id).Should().BeEquivalentTo(new[]
        {
            busyVersions[0].Id, // named
            busyVersions[1].Id, // recent
            busyVersions[4].Id, busyVersions[5].Id, // the document's latest two
            quietVersion.Id,
        });
    }

    // ---- helpers ----

    private Document AddDocument(Project project)
    {
        var document = new Document(project.WorkspaceId, project.Id, "Brief", Guid.NewGuid());
        _documents.Documents.Add(document);
        return document;
    }

    private Source AddSource()
    {
        var source = new Source(_project.Id, ConnectorType.WebPage, "Page", """{"url":"https://example.com"}""");
        _sources.Sources.Add(source);
        return source;
    }

    private LiveSection Reads(Source source, Document? document = null)
    {
        var section = NewSection(document ?? _document, SectionRhythm.OnChange(), LiveSectionMode.KeepCurrent, "Keep", Start.UtcDateTime);
        section.SetInputs([new(SectionInputKind.Source, source.Id)], Start.UtcDateTime);
        return section;
    }

    private LiveSection Pending(
        SectionRhythm rhythm, TimeSpan changedAgo, LiveSectionMode mode = LiveSectionMode.KeepCurrent, string instruction = "Keep",
        TriggerType reason = TriggerType.SourceChange, Document? document = null)
    {
        var section = NewSection(document ?? _document, rhythm, mode, instruction, Start.UtcDateTime);
        section.MarkInputsChanged(reason, Start.UtcDateTime - changedAgo, new LiveSectionsOptions().Debounce);
        return section;
    }

    private LiveSection Placed(TimeSpan placedAgo) => NewSection(_document, SectionRhythm.OnChange(), LiveSectionMode.KeepCurrent, "", Start.UtcDateTime - placedAgo);

    private LiveSection Unplaced(TimeSpan createdAgo)
    {
        var section = new LiveSection(_document.Id, _workspace.Id, "S", "", LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Top, Guid.NewGuid(), Start.UtcDateTime - createdAgo, placedAt: null);
        _store.Sections.Add(section);
        return section;
    }

    private LiveSection NewSection(Document document, SectionRhythm rhythm, LiveSectionMode mode, string instruction, DateTime createdAt)
    {
        var section = new LiveSection(document.Id, document.WorkspaceId, "S", instruction, mode, ChangesMode.AskFirst, rhythm,
            AddPosition.Top, Guid.NewGuid(), createdAt, createdAt);
        _store.Sections.Add(section);
        return section;
    }

    private SourceCheckSweep SourceSweep() => new(
        new InMemoryLiveSectionRepository(_store), _jobs, Options.Create(new WorkerOptions()), _time, NullLogger<SourceCheckSweep>.Instance);

    private SectionRhythmSweep RhythmSweep(bool ai) => new(
        new InMemoryLiveSectionRepository(_store), _jobs, _workspaces, ModelCalls(),
        Options.Create(new AiOptions { Provider = ai ? AiProvider.OpenAI : AiProvider.None }),
        Options.Create(new WorkerOptions()), _time, NullLogger<SectionRhythmSweep>.Instance);

    private ModelCallCaps ModelCalls() => new(_calls, Options.Create(_live), Options.Create(new Arxtic.Application.Assistant.AssistantOptions()), _time);

    private SectionPlacementSweep PlacementSweep() => new(
        new InMemoryLiveSectionRepository(_store), _workspaces,
        new DocumentLiveSections(new InMemoryLiveSectionRepository(_store), new InMemorySectionRunRepository(), _jobs,
            new InMemoryCommentRepository(), new InMemoryDocumentDeletionLedgerRepository(), NullLogger<DocumentLiveSections>.Instance),
        _jobs, _time, NullLogger<SectionPlacementSweep>.Instance);

    /// <summary>Jobs that refuse to queue one target.</summary>
    private sealed class ThrowingJobs(InMemoryJobRepository inner, Guid refused) : IUpdateJobRepository
    {
        public Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default) => inner.ClaimNextJobAsync(lockId, lane, cancellationToken);
        public Task<UpdateJob> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken = default, bool merge = true) =>
            job.TargetId == refused ? throw new InvalidOperationException("boom") : inner.EnqueueAsync(job, cancellationToken, merge);
        public Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
        public Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) => inner.GetActiveAsync(kind, targetId, cancellationToken);
        public Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) => inner.GetLatestAsync(kind, targetId, cancellationToken);
        public Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) => inner.ListStuckRunningAsync(startedBeforeUtc, cancellationToken);
        public Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default) => inner.DeleteByTargetAsync(targetId, cancellationToken);
        public Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default) => inner.PruneFinishedAsync(createdBeforeUtc, cancellationToken);
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => inner.SaveChangesAsync(cancellationToken);
    }

    private sealed class CountingPruner : ISourceSnapshotPruner
    {
        public int Runs { get; private set; }

        public Task<int> PruneAsync(CancellationToken ct = default)
        {
            Runs++;
            return Task.FromResult(0);
        }
    }
}
