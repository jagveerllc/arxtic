using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Pipeline;

public enum SectionRunStatus
{
    Running,

    /// <summary>The run changed the document (a suggestion, or edits applied directly) or marked the section stale.</summary>
    Succeeded,

    /// <summary>Nothing to change: the inputs were the same as last time, or the model found nothing to update.</summary>
    NoChange,

    /// <summary>The run couldn't happen, though nothing is wrong with it (the section is detached, nobody to charge).</summary>
    Skipped,

    Failed
}

/// <summary>
/// One run of a live section (CONTRACTS C11): what it read (<see cref="InputsJson"/>, hashed as
/// <see cref="InputsHash"/>), the model and tokens it used, and the suggestion it produced.
/// </summary>
public class SectionRun
{
    public const int MaxErrorLength = 2000;

    public Guid Id { get; private set; }
    public Guid SectionId { get; private set; }

    /// <summary>The job that ran it; null for runs made without one (tests, tools).</summary>
    public Guid? JobId { get; private set; }

    public TriggerType Trigger { get; private set; }
    public SectionRunStatus Status { get; private set; }

    /// <summary>
    /// JSON: <c>{"sources":[{"sourceId","snapshotId","contentHash"}],"upstream":[{"sectionId","hash"}]}</c>.
    /// </summary>
    public string? InputsJson { get; private set; }

    public string? InputsHash { get; private set; }
    public string? ModelName { get; private set; }
    public long PromptTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public Guid? SuggestionId { get; private set; }
    public string? Error { get; private set; }
    public DateTime StartedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }

    private SectionRun() { } // For EF Core

    public SectionRun(Guid sectionId, Guid? jobId, TriggerType trigger, DateTime startedAt)
    {
        if (sectionId == Guid.Empty)
            throw new ArgumentException("Section id is required", nameof(sectionId));

        Id = Guid.NewGuid();
        SectionId = sectionId;
        JobId = jobId;
        Trigger = trigger;
        Status = SectionRunStatus.Running;
        StartedAt = startedAt;
    }

    public void RecordInputs(string inputsJson, string inputsHash)
    {
        InputsJson = inputsJson;
        InputsHash = inputsHash;
    }

    public void RecordModel(string model) => ModelName = model;

    /// <summary>Adds tokens a model call used (the run's own call, and source summaries).</summary>
    public void AddTokens(long promptTokens, long outputTokens)
    {
        PromptTokens += Math.Max(0, promptTokens);
        OutputTokens += Math.Max(0, outputTokens);
    }

    public void AttachSuggestion(Guid suggestionId) => SuggestionId = suggestionId;

    public void Complete(SectionRunStatus status, DateTime completedAt, string? error = null)
    {
        if (status == SectionRunStatus.Running)
            throw new RuleException(400, "A run completes with an outcome");
        if (Status != SectionRunStatus.Running)
            throw new InvalidOperationException($"The run already finished ({Status})");

        Status = status;
        CompletedAt = completedAt;
        Error = string.IsNullOrWhiteSpace(error) ? null : error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
    }
}

public interface ISectionRunRepository
{
    Task<SectionRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The latest run a job made (a retried job makes one per attempt).</summary>
    Task<SectionRun?> GetLatestByJobAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>The section's runs, newest first.</summary>
    Task<IReadOnlyList<SectionRun>> ListBySectionAsync(Guid sectionId, int limit, CancellationToken cancellationToken = default);

    Task AddAsync(SectionRun run, CancellationToken cancellationToken = default);

    /// <summary>Removes a run that never did anything (it was postponed). Takes effect on save.</summary>
    void Remove(SectionRun run);

    /// <summary>
    /// Deletes finished runs started before <paramref name="startedBeforeUtc"/>, keeping each section's latest run.
    /// Returns how many were deleted.
    /// </summary>
    Task<int> PruneAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default);

    /// <summary>Deletes the runs of these sections, and their deletion ledgers, at once (not on the next save).</summary>
    Task DeleteBySectionsAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
