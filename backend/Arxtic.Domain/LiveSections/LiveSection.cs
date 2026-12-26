using Arxtic.Domain.Pipeline;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.LiveSections;

/// <summary>
/// A part of a document that Arxtic maintains. The document holds a <c>liveSection</c> node with this
/// id; its settings, inputs and run state live here. <see cref="Status"/> says whether it is maintained and
/// <see cref="State"/> what its header shows.
/// <para>
/// <b>Pending inputs.</b> When a source or upstream section it reads changes, <see cref="InputsChangedAt"/> records
/// the first unprocessed change and <see cref="DueAt"/> when the rhythm runs it. A run takes the pending change when
/// it starts (<see cref="TakePendingInputs"/>) and gives it back if it fails, so a change arriving during a run waits
/// for the next one and none is lost. A pending change has one reason: an explicit Update now outranks a change of
/// content (a source or upstream section), which outranks a change of settings.
/// </para>
/// </summary>
public class LiveSection
{
    public const int MaxTitleLength = 200;
    public const int MaxInstructionLength = 2000;
    public const int MaxModelLength = 200;
    public const int MaxStaleReasonLength = 500;
    public const int MaxErrorLength = 2000;
    public const int MaxInputs = 20;

    /// <summary>The most upstream hops a change travels (CONTRACTS C11).</summary>
    public const int MaxUpstreamDepth = 16;

    private readonly List<LiveSectionInput> _inputs = [];

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }

    /// <summary>The document's workspace, kept here so limits, sweeps and access checks don't need the document.</summary>
    public Guid WorkspaceId { get; private set; }

    public string Title { get; private set; } = string.Empty;
    public string Instruction { get; private set; } = string.Empty;
    public LiveSectionMode Mode { get; private set; }
    public ChangesMode Changes { get; private set; }

    public RhythmKind RhythmKind { get; private set; }
    public TimeOnly? RhythmTime { get; private set; }
    public DayOfWeek? RhythmWeekday { get; private set; }
    public string RhythmTimeZone { get; private set; } = SectionRhythm.DefaultTimeZone;

    public AddPosition AddPosition { get; private set; }

    /// <summary>
    /// The model a person chose for this section's runs (CONTRACTS C51), one the server offered then; null runs the
    /// server's default. A model the server no longer offers runs the default too.
    /// </summary>
    public string? AiModel { get; private set; }

    /// <summary>Someone paused the section. Kept while it is detached, so re-attaching restores it.</summary>
    public bool Paused { get; private set; }

    /// <summary>
    /// It is paused because it came back past the workspace's <c>live_sections</c> limit, which its header says. Any
    /// paused section can't run, by Update now either, until the limit leaves room for it. Cleared when it is resumed.
    /// </summary>
    public bool PausedForLimit { get; private set; }

    /// <summary>When the section's node went missing from the document; null while it is there.</summary>
    public DateTime? DetachedAt { get; private set; }

    /// <summary>Derived from <see cref="Paused"/> and <see cref="DetachedAt"/>, and stored for queries.</summary>
    public LiveSectionStatus Status { get; private set; }

    /// <summary>
    /// What this row alone says. Whether its sources can be read, and whether it has any content, is added by
    /// <c>SectionStates</c>, which every view uses.
    /// </summary>
    public LiveSectionState State =>
        RunStartedAt is not null ? LiveSectionState.Running
        : LastError is not null ? LiveSectionState.Failing
        : PendingSuggestions > 0 ? LiveSectionState.ChangesWaiting
        : StaleReason is not null ? LiveSectionState.Stale
        : InputsChangedAt is not null ? LiveSectionState.UpdateDue
        : KeptAt is not null ? LiveSectionState.KeptAsWritten
        : LiveSectionState.UpToDate;

    /// <summary>A Watch section's inputs changed: which ones. Cleared when its content is brought up to date.</summary>
    public string? StaleReason { get; private set; }

    /// <summary>Pending suggestions of the section, as last counted.</summary>
    public int PendingSuggestions { get; private set; }

    /// <summary>When the current run started; null while none runs.</summary>
    public DateTime? RunStartedAt { get; private set; }

    /// <summary>Why the last run failed for good; null after a run that didn't fail.</summary>
    public string? LastError { get; private set; }

    public string? LastInputsHash { get; private set; }
    public DateTime? LastRunAt { get; private set; }

    /// <summary>When an update last went into the section's text: accepted, or applied directly. Never when it was suggested.</summary>
    public DateTime? LastChangedAt { get; private set; }

    /// <summary>
    /// When someone rejected an update, while its source still says the same: the section differs from its source on
    /// purpose. A run clears it once the source says something else, and so does an update that goes in.
    /// </summary>
    public DateTime? KeptAt { get; private set; }

    /// <summary>The first change to the section's inputs that no run has processed yet.</summary>
    public DateTime? InputsChangedAt { get; private set; }

    /// <summary>What the pending change is: a source, an upstream section, the section's settings, or an Update now.</summary>
    public TriggerType? InputsChangedBy { get; private set; }

    /// <summary>Who asked for the pending run (a settings change or an Update now), who is charged for it.</summary>
    public Guid? InputsChangedByUserId { get; private set; }

    /// <summary>When the pending change is due to run: the change plus the debounce, or the rhythm's next slot.</summary>
    public DateTime? DueAt { get; private set; }

    /// <summary>
    /// How many upstream hops the pending change has come through (0 for a change of the section's own inputs). A
    /// change is passed on to dependents at most <see cref="MaxUpstreamDepth"/> hops from where it started.
    /// </summary>
    public int UpstreamDepth { get; private set; }

    /// <summary>
    /// When the section was first seen in the document. Null for one the editor inserts itself after it is created
    /// (<c>clientInserted</c>), until its node arrives.
    /// </summary>
    public DateTime? PlacedAt { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    /// <summary>What it reads, in the order people gave them: when two sources disagree, the first counts.</summary>
    public IReadOnlyList<LiveSectionInput> Inputs => [.. _inputs.OrderBy(i => i.Position)];

    public SectionRhythm Rhythm => new(RhythmKind, RhythmTime, RhythmWeekday, RhythmTimeZone);

    /// <summary>The run is due on a schedule (not paused, not detached).</summary>
    public bool IsActive => Status == LiveSectionStatus.Active;

    private LiveSection() { } // For EF Core

    /// <param name="placedAt">When the node is in the document; null when the editor inserts it afterwards.</param>
    /// <param name="id">The section's id when it must be known first (a template's markers); otherwise a new one.</param>
    public LiveSection(
        Guid documentId,
        Guid workspaceId,
        string title,
        string? instruction,
        LiveSectionMode mode,
        ChangesMode changes,
        SectionRhythm rhythm,
        AddPosition addPosition,
        Guid createdByUserId,
        DateTime now,
        DateTime? placedAt,
        Guid? id = null)
    {
        if (documentId == Guid.Empty)
            throw new ArgumentException("Document id is required", nameof(documentId));
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));

        Id = id is { } given && given != Guid.Empty ? given : Guid.NewGuid();
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        PlacedAt = placedAt;
        ApplySettings(title, instruction, mode, changes, rhythm, addPosition);
        UpdatedAt = now;
        RecomputeStatus();
    }

    /// <summary>
    /// Replaces the settings. Returns true when what a run produces changes (the instruction, mode or add
    /// position), so the section should run again.
    /// </summary>
    public bool Update(
        string title, string? instruction, LiveSectionMode mode, ChangesMode changes, SectionRhythm rhythm,
        AddPosition addPosition, DateTime now, TimeSpan debounce)
    {
        var before = (Instruction, Mode, AddPosition);
        var rhythmBefore = Rhythm;
        ApplySettings(title, instruction, mode, changes, rhythm, addPosition);
        UpdatedAt = now;
        if (Mode != LiveSectionMode.Watch)
            StaleReason = null;
        if (Rhythm != rhythmBefore && InputsChangedAt is { } at && InputsChangedBy is { } reason)
            DueAt = DueFor(reason, at, debounce);
        return before != (Instruction, Mode, AddPosition);
    }

    /// <summary>
    /// A copy of this section for a duplicated document (CONTRACTS C12): the same title, instruction, mode, rhythm, add
    /// position and pause, but Ask first; the same inputs, each remembering the snapshots this one has seen and last used,
    /// with <paramref name="mapSection"/> pointing an upstream input at the copy of a section duplicated with it; and what
    /// it last read (its inputs hash, a Watch section's stale reason), so inputs that haven't changed cost the copy no
    /// run. A change this one hasn't run for yet, a run under way, or <paramref name="catchUp"/> (suggestions of this one
    /// are waiting, which the copy doesn't hold) leaves a change pending on the copy, due by its rhythm; then the copy
    /// forgets the inputs hash, so that run reaches the model. The copy has no run history, suggestions or errors.
    /// </summary>
    /// <param name="id">The copy's ID: the one its node in the new document carries.</param>
    public LiveSection CopyFor(
        Guid documentId, Guid id, Guid createdByUserId, DateTime now, Func<Guid, Guid> mapSection, bool catchUp, TimeSpan debounce)
    {
        var copy = new LiveSection(documentId, WorkspaceId, Title, Instruction, Mode, ChangesMode.AskFirst, Rhythm, AddPosition,
            createdByUserId, now, placedAt: now, id: id) { AiModel = AiModel };
        foreach (var input in Inputs)
        {
            var target = input.Kind == SectionInputKind.Section ? mapSection(input.TargetId) : input.TargetId;
            copy._inputs.Add(LiveSectionInput.CopyOf(input, copy.Id, target, now));
        }
        var behind = catchUp || RunStartedAt is not null || InputsChangedAt is not null;
        copy.Paused = Paused;
        copy.LastInputsHash = behind ? null : LastInputsHash;
        copy.StaleReason = StaleReason;
        copy.RecomputeStatus();
        if (behind)
        {
            var reason = InputsChangedBy is TriggerType.UpstreamChange or TriggerType.SettingsChange ? InputsChangedBy.Value : TriggerType.SourceChange;
            copy.MarkInputsChanged(reason, now, debounce, requestedBy: reason == TriggerType.SettingsChange ? createdByUserId : null);
        }
        return copy;
    }

    /// <summary>
    /// Chooses the model this section's runs use (C51): null or blank for the server's default. Returns true when it
    /// changed. The caller checks the model is one the server offers.
    /// </summary>
    public bool SetModel(string? model, DateTime now)
    {
        model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        if (model is { Length: > MaxModelLength })
            throw new RuleException(400, $"Model must be {MaxModelLength} characters or less");
        if (string.Equals(model, AiModel, StringComparison.Ordinal))
            return false;
        AiModel = model;
        UpdatedAt = now;
        return true;
    }

    public void Rename(string title, DateTime now)
    {
        ApplySettings(title, Instruction, Mode, Changes, Rhythm, AddPosition);
        UpdatedAt = now;
    }

    /// <summary>
    /// Replaces the inputs, keeping what each kept input remembers (the snapshot it last used). Returns true when
    /// the enabled inputs or their order changed. The caller checks the inputs exist and don't make a cycle.
    /// </summary>
    /// <exception cref="ArgumentException">More than <see cref="MaxInputs"/>, a repeated input, or the section itself.</exception>
    public bool SetInputs(IReadOnlyList<SectionInputSpec> inputs, DateTime now)
    {
        if (inputs.Count > MaxInputs)
            throw new RuleException(400, $"A section reads at most {MaxInputs} inputs.");
        if (inputs.Any(i => i.Kind == SectionInputKind.Section && i.TargetId == Id))
            throw new RuleException(400, "A section can't read itself.");
        if (inputs.GroupBy(i => (i.Kind, i.TargetId)).Any(g => g.Count() > 1))
            throw new RuleException(400, "Each input may be listed once.");

        var before = EnabledKeys();
        var kept = new List<LiveSectionInput>();
        foreach (var spec in inputs)
        {
            var input = _inputs.FirstOrDefault(i => i.Kind == spec.Kind && i.TargetId == spec.TargetId)
                ?? new LiveSectionInput(Id, spec.Kind, spec.TargetId, spec.Enabled, now, spec.SeenSnapshotId);
            input.Set(spec.Enabled, kept.Count);
            kept.Add(input);
        }
        _inputs.Clear();
        _inputs.AddRange(kept);
        UpdatedAt = now;
        return !before.SequenceEqual(EnabledKeys());
    }

    public IEnumerable<Guid> SourceIds(bool enabledOnly = true) =>
        Inputs.Where(i => i.Kind == SectionInputKind.Source && (i.Enabled || !enabledOnly)).Select(i => i.TargetId);

    public IEnumerable<Guid> UpstreamSectionIds(bool enabledOnly = true) =>
        Inputs.Where(i => i.Kind == SectionInputKind.Section && (i.Enabled || !enabledOnly)).Select(i => i.TargetId);

    /// <summary>Whether every enabled input reading <paramref name="sourceId"/> has seen <paramref name="snapshotId"/>.</summary>
    public bool HasSeenSnapshot(Guid sourceId, Guid snapshotId) =>
        _inputs.Where(i => i.Enabled && i.SourceId == sourceId).All(i => i.LastSeenSnapshotId == snapshotId);

    /// <summary>The snapshot of <paramref name="sourceId"/> the section was last marked for (or started from), if any.</summary>
    public Guid? LastSeenSnapshotOf(Guid sourceId) =>
        _inputs.FirstOrDefault(i => i.Enabled && i.SourceId == sourceId)?.LastSeenSnapshotId;

    /// <summary>Records that the section was marked for <paramref name="snapshotId"/>. Saved with the mark.</summary>
    public void SeeSnapshot(Guid sourceId, Guid snapshotId)
    {
        foreach (var input in _inputs.Where(i => i.Enabled && i.SourceId == sourceId))
            input.See(snapshotId);
    }

    public void Pause(DateTime now)
    {
        Paused = true;
        UpdatedAt = now;
        RecomputeStatus();
    }

    public void Resume(DateTime now)
    {
        Paused = false;
        PausedForLimit = false;
        UpdatedAt = now;
        RecomputeStatus();
    }

    /// <summary>A run found the node: the section counts as placed from now, if it wasn't. Never re-attaches it.</summary>
    public void MarkFirstPlaced(DateTime now) => PlacedAt ??= now;

    /// <summary>
    /// The node was seen in the document (the editor inserted it, or it came back). <paramref name="paused"/> brings a
    /// detached section back paused for the limit (the workspace is at its <c>live_sections</c> limit).
    /// </summary>
    public void MarkPlaced(DateTime now, bool paused = false)
    {
        PlacedAt ??= now;
        if (DetachedAt is not null)
        {
            DetachedAt = null;
            if (paused)
                (Paused, PausedForLimit) = (true, true);
            UpdatedAt = now;
            RecomputeStatus();
        }
    }

    /// <summary>The node is no longer in the document. Runs stop until it comes back.</summary>
    public void Detach(DateTime now)
    {
        if (DetachedAt is not null)
            return;
        DetachedAt = now;
        UpdatedAt = now;
        RecomputeStatus();
    }

    /// <summary>
    /// Records a change to the section's inputs. The first unprocessed change sets the time, so a stream of changes
    /// can't hold a section back; a change of a higher rank takes over the reason and requester (an Update now
    /// outranks a change of content, which outranks a change of settings) and may make the run due sooner.
    /// </summary>
    /// <param name="debounce">How long an On change section waits after a change.</param>
    /// <param name="requestedBy">Who asked: the editor of a settings change, or the person who pressed Update now.</param>
    /// <param name="depth">For an upstream change, how many hops it has come through.</param>
    public void MarkInputsChanged(TriggerType reason, DateTime now, TimeSpan debounce, Guid? requestedBy = null, int depth = 0)
    {
        var due = DueFor(reason, now, debounce);
        if (InputsChangedAt is null)
        {
            InputsChangedAt = now;
            InputsChangedBy = reason;
            InputsChangedByUserId = requestedBy;
            DueAt = due;
            UpstreamDepth = reason == TriggerType.UpstreamChange ? depth : 0;
            return;
        }
        if (Rank(reason) > Rank(InputsChangedBy ?? reason))
        {
            InputsChangedBy = reason;
            InputsChangedByUserId = requestedBy;
        }
        if (reason != TriggerType.UpstreamChange || depth < UpstreamDepth)
            UpstreamDepth = reason == TriggerType.UpstreamChange ? depth : 0;
        if (due < DueAt || DueAt is null)
            DueAt = due;
    }

    /// <summary>A run takes the pending change; <see cref="RestorePendingInputs"/> gives it back if the run fails.</summary>
    public PendingInputs? TakePendingInputs()
    {
        if (InputsChangedAt is not { } at)
            return null;
        var pending = new PendingInputs(at, InputsChangedBy ?? TriggerType.SourceChange, InputsChangedByUserId, DueAt, UpstreamDepth);
        InputsChangedAt = null;
        InputsChangedBy = null;
        InputsChangedByUserId = null;
        DueAt = null;
        UpstreamDepth = 0;
        return pending;
    }

    /// <summary>Gives back a change a failed run took, merged with any change recorded meanwhile.</summary>
    public void RestorePendingInputs(PendingInputs? pending)
    {
        if (pending is null)
            return;
        if (InputsChangedAt is null)
        {
            InputsChangedAt = pending.At;
            InputsChangedBy = pending.Reason;
            InputsChangedByUserId = pending.RequestedBy;
            DueAt = pending.DueAt;
            UpstreamDepth = pending.Depth;
            return;
        }
        if (pending.At < InputsChangedAt)
            InputsChangedAt = pending.At;
        if (Rank(pending.Reason) > Rank(InputsChangedBy ?? pending.Reason))
        {
            InputsChangedBy = pending.Reason;
            InputsChangedByUserId = pending.RequestedBy;
        }
        if (pending.DueAt < DueAt)
            DueAt = pending.DueAt;
    }

    /// <summary>
    /// A run found every block it would change held by people's suggestions (CONTRACTS C20.5): the change it ran for is
    /// kept, with its reason and requester, but isn't due (<see cref="DueAt"/> null), so the rhythm doesn't run it again
    /// while they wait. Resolving the last of them marks the section again (<see cref="MarkInputsChanged"/>), which makes
    /// it due. A change recorded while the run went on stays due.
    /// </summary>
    public void HoldPendingInputs(PendingInputs pending)
    {
        if (InputsChangedAt is not null)
            RestorePendingInputs(pending);
        else
            RestorePendingInputs(pending with { DueAt = null });
    }

    /// <summary>Its change waits for people's suggestions to be resolved (<see cref="HoldPendingInputs"/>).</summary>
    public bool WaitingForPeople => InputsChangedAt is not null && DueAt is null;

    /// <summary>When a change for <paramref name="reason"/> at <paramref name="at"/> is due: Update now at once; else the rhythm.</summary>
    private DateTime DueFor(TriggerType reason, DateTime at, TimeSpan debounce) =>
        reason == TriggerType.Manual ? at
        : RhythmKind == RhythmKind.OnChange ? at + debounce
        : Rhythm.NextSlot(at) ?? at;

    private static int Rank(TriggerType reason) => reason switch
    {
        TriggerType.Manual => 3,
        TriggerType.SettingsChange => 1,
        _ => 2
    };

    public void StartRun(DateTime now) => RunStartedAt = now;

    /// <summary>The run stopped before it could do anything (it was postponed): the section is as it was.</summary>
    public void AbandonRun() => RunStartedAt = null;

    /// <summary>
    /// The run finished without failing. <paramref name="inputsHash"/> is what it read (null keeps the previous
    /// one, for a run that didn't get that far); <paramref name="changed"/> means its update went into the text.
    /// </summary>
    public void CompleteRun(string? inputsHash, bool changed, DateTime now)
    {
        RunStartedAt = null;
        LastError = null;
        LastRunAt = now;
        if (inputsHash is not null)
            LastInputsHash = inputsHash;
        if (changed)
            RecordChange(now);
    }

    /// <summary>A Watch section's inputs changed: it is stale until its content is brought up to date.</summary>
    public void MarkStale(string reason, string inputsHash, DateTime now)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "The inputs changed." : reason.Trim();
        StaleReason = text.Length > MaxStaleReasonLength ? text[..MaxStaleReasonLength] : text;
        CompleteRun(inputsHash, changed: false, now);
    }

    /// <summary>An update went into the text (accepted, or applied directly): it is up to date again.</summary>
    public void RecordChange(DateTime now)
    {
        LastChangedAt = now;
        StaleReason = null;
        KeptAt = null;
    }

    /// <summary>
    /// Someone decided the section stays as it is, though its inputs changed: they rejected an update, or said a stale
    /// Watch section needs none.
    /// </summary>
    public void KeepAsWritten(DateTime now)
    {
        StaleReason = null;
        KeptAt = now;
    }

    /// <summary>Its inputs no longer say what was rejected: a run found the facts changed.</summary>
    public void ClearKept() => KeptAt = null;

    /// <summary>
    /// The run failed. <paramref name="final"/> means no retry follows, so the header shows Failing; otherwise the
    /// section waits for the retry in its previous state.
    /// </summary>
    public void FailRun(string error, bool final, DateTime now)
    {
        RunStartedAt = null;
        LastRunAt = now;
        if (final)
        {
            var text = string.IsNullOrWhiteSpace(error) ? "The run failed." : error.Trim();
            LastError = text.Length > MaxErrorLength ? text[..MaxErrorLength] : text;
        }
    }

    /// <summary>The number of pending suggestions changed (a run made one, or one was resolved).</summary>
    public void SetPendingSuggestions(int count) => PendingSuggestions = Math.Max(0, count);

    private void ApplySettings(
        string title, string? instruction, LiveSectionMode mode, ChangesMode changes, SectionRhythm rhythm, AddPosition addPosition)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new RuleException(400, "Title is required");
        title = title.Trim();
        if (title.Length > MaxTitleLength)
            throw new RuleException(400, $"Title must be {MaxTitleLength} characters or less");
        instruction = instruction?.Trim() ?? string.Empty;
        if (instruction.Length > MaxInstructionLength)
            throw new RuleException(400, $"Instruction must be {MaxInstructionLength} characters or less");
        if (!Enum.IsDefined(mode))
            throw new RuleException(400, "Unknown mode");
        if (!Enum.IsDefined(changes))
            throw new RuleException(400, "Unknown changes setting");
        if (!Enum.IsDefined(addPosition))
            throw new RuleException(400, "Unknown add position");
        ArgumentNullException.ThrowIfNull(rhythm);

        Title = title;
        Instruction = instruction;
        Mode = mode;
        Changes = changes;
        RhythmKind = rhythm.Kind;
        RhythmTime = rhythm.Time;
        RhythmWeekday = rhythm.Weekday;
        RhythmTimeZone = rhythm.TimeZone;
        AddPosition = addPosition;
    }

    private List<(SectionInputKind, Guid)> EnabledKeys() =>
        Inputs.Where(i => i.Enabled).Select(i => (i.Kind, i.TargetId)).ToList();

    private void RecomputeStatus() =>
        Status = DetachedAt is not null ? LiveSectionStatus.Detached
            : Paused ? LiveSectionStatus.Paused
            : LiveSectionStatus.Active;
}

/// <summary>An input as a request names it: a source or an upstream section, and whether it is on.</summary>
/// <param name="SeenSnapshotId">For a new source input, the source's latest snapshot: what the section's first run reads, so
/// a check that finds it again doesn't count as a change (<see cref="LiveSectionInput.LastSeenSnapshotId"/>).</param>
public sealed record SectionInputSpec(SectionInputKind Kind, Guid TargetId, bool Enabled = true, Guid? SeenSnapshotId = null);

/// <summary>A change to a section's inputs that a run took: when it happened, what it was, who asked, when it was due.</summary>
public sealed record PendingInputs(DateTime At, TriggerType Reason, Guid? RequestedBy, DateTime? DueAt, int Depth);

/// <summary>
/// One thing a section reads: a source (<see cref="SourceId"/>) or an upstream section (<see cref="UpstreamSectionId"/>).
/// <see cref="LastSnapshotId"/> is the source snapshot the section's last run used, so the next run's diff covers
/// everything since.
/// </summary>
public class LiveSectionInput
{
    public Guid Id { get; private set; }
    public Guid SectionId { get; private set; }
    public SectionInputKind Kind { get; private set; }
    public Guid? SourceId { get; private set; }
    public Guid? UpstreamSectionId { get; private set; }
    public bool Enabled { get; private set; }

    /// <summary>Its place in the section's list.</summary>
    public int Position { get; private set; }

    public Guid? LastSnapshotId { get; private set; }

    /// <summary>
    /// The source snapshot the section was last marked inputs-changed for (or the one it started from). A check that
    /// reports another one marks it, whether that check found the change or a retry finds it again (CONTRACTS C11).
    /// </summary>
    public Guid? LastSeenSnapshotId { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public Guid TargetId => SourceId ?? UpstreamSectionId ?? Guid.Empty;

    private LiveSectionInput() { } // For EF Core

    internal LiveSectionInput(Guid sectionId, SectionInputKind kind, Guid targetId, bool enabled, DateTime now, Guid? seenSnapshotId = null)
    {
        if (targetId == Guid.Empty)
            throw new ArgumentException("An input names a source or a section", nameof(targetId));
        if (!Enum.IsDefined(kind))
            throw new RuleException(400, "Unknown input kind");

        Id = Guid.NewGuid();
        SectionId = sectionId;
        Kind = kind;
        SourceId = kind == SectionInputKind.Source ? targetId : null;
        UpstreamSectionId = kind == SectionInputKind.Section ? targetId : null;
        Enabled = enabled;
        CreatedAt = now;
        LastSeenSnapshotId = kind == SectionInputKind.Source ? seenSnapshotId : null;
    }

    /// <summary>The same input for a copy of its section (<see cref="LiveSection.CopyFor"/>), reading <paramref name="targetId"/>.</summary>
    internal static LiveSectionInput CopyOf(LiveSectionInput input, Guid sectionId, Guid targetId, DateTime now) =>
        new(sectionId, input.Kind, targetId, input.Enabled, now, input.LastSeenSnapshotId) { Position = input.Position, LastSnapshotId = input.LastSnapshotId };

    internal void Set(bool enabled, int position)
    {
        Enabled = enabled;
        Position = position;
    }

    internal void See(Guid snapshotId) => LastSeenSnapshotId = snapshotId;

    /// <summary>The run used this snapshot of the source.</summary>
    public void RecordSnapshotUsed(Guid snapshotId) => LastSnapshotId = snapshotId;
}

/// <summary>
/// An entry an Add new items section knows about (<c>live_section_items</c>), by its key (a feed GUID,
/// URL or release id). Checks record new items as <see cref="SectionItemState.Pending"/> with what the built-in
/// format needs; a run writes them and marks them <see cref="SectionItemState.Added"/>, so each is added once.
/// </summary>
public class LiveSectionItem
{
    public const int MaxKeyLength = 1000;
    public const int MaxTitleLength = 500;
    public const int MaxUrlLength = 2000;

    public Guid SectionId { get; private set; }
    public string ItemKey { get; private set; } = string.Empty;
    public Guid SourceId { get; private set; }
    public string? Title { get; private set; }
    public string? Url { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public SectionItemState State { get; private set; }

    /// <summary>The suggestion that added it, while that one may still be superseded.</summary>
    public Guid? SuggestionId { get; private set; }

    public DateTime FirstSeenAt { get; private set; }
    public DateTime? AddedAt { get; private set; }

    private LiveSectionItem() { } // For EF Core

    public LiveSectionItem(
        Guid sectionId, Guid sourceId, string itemKey, string? title, string? url, DateTimeOffset? publishedAt,
        SectionItemState state, DateTime now)
    {
        if (sectionId == Guid.Empty)
            throw new ArgumentException("Section id is required", nameof(sectionId));
        if (string.IsNullOrWhiteSpace(itemKey) || itemKey.Length > MaxKeyLength)
            throw new RuleException(400, $"An item key is 1 to {MaxKeyLength} characters");

        SectionId = sectionId;
        SourceId = sourceId;
        ItemKey = itemKey;
        Title = Cut(title, MaxTitleLength);
        Url = url is { Length: > 0 and <= MaxUrlLength } ? url : null;
        PublishedAt = publishedAt?.ToUniversalTime();
        State = state;
        FirstSeenAt = now;
        AddedAt = state == SectionItemState.Added ? now : null;
    }

    /// <summary>
    /// The same entry for the copy of its section in a duplicated document (CONTRACTS C12), as it stands, except one that
    /// a pending suggestion of the original added (<paramref name="returnToPending"/>): the copy doesn't hold that
    /// suggestion, so its next run writes the entry.
    /// </summary>
    public LiveSectionItem CopyFor(Guid sectionId, bool returnToPending)
    {
        if (sectionId == Guid.Empty)
            throw new ArgumentException("Section id is required", nameof(sectionId));
        var pending = returnToPending && State == SectionItemState.Added;
        return new LiveSectionItem
        {
            SectionId = sectionId,
            SourceId = SourceId,
            ItemKey = ItemKey,
            Title = Title,
            Url = Url,
            PublishedAt = PublishedAt,
            State = pending ? SectionItemState.Pending : State,
            SuggestionId = null,
            FirstSeenAt = FirstSeenAt,
            AddedAt = pending ? null : AddedAt
        };
    }

    public void MarkAdded(Guid? suggestionId, DateTime now)
    {
        State = SectionItemState.Added;
        SuggestionId = suggestionId;
        AddedAt = now;
    }

    public void MarkSkipped(DateTime now)
    {
        State = SectionItemState.Skipped;
        AddedAt = now;
    }

    /// <summary>The reject that skipped it was taken back: its suggestion waits again.</summary>
    public void ReturnToAdded() => State = SectionItemState.Added;

    /// <summary>The suggestion that added it was superseded: the next run writes it again.</summary>
    public void ReturnToPending()
    {
        State = SectionItemState.Pending;
        SuggestionId = null;
        AddedAt = null;
    }

    private static string? Cut(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        return text.Length <= max ? text : text[..max];
    }
}
