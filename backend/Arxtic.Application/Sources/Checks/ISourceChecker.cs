namespace Arxtic.Application.Sources;

/// <summary>
/// Checks a source for changes (CONTRACTS C10): fetches it once, using its cheapest change signal, normalizes and
/// hashes the text, and records a snapshot when the content changed or the check failed.
/// </summary>
public interface ISourceChecker
{
    Task<SourceCheckResult> CheckAsync(Guid sourceId, SourceCheckReason reason, CancellationToken ct = default);
}

/// <summary>Told when a check changed whether a source can be read (<see cref="Domain.Sources.Source.IsUnreadable"/>).</summary>
public interface ISourceReadabilityListener
{
    /// <summary>Must not throw for a failure of its own: the check is already saved.</summary>
    Task ReadabilityChangedAsync(Domain.Sources.Source source, CancellationToken cancellationToken);
}

public enum SourceCheckReason
{
    Schedule,
    Manual,
    FirstFill,
    Webhook
}

public enum SourceCheckOutcome
{
    Changed,
    Unchanged,
    Failed,

    /// <summary>
    /// The check couldn't start in time (every web page extraction slot was taken), or the provider is rate-limiting
    /// (<see cref="SourceCheckResult.RetryAfter"/>). Nothing was recorded and the source is untouched; queue the check
    /// again shortly.
    /// </summary>
    Busy
}

/// <param name="SourceId">The source checked.</param>
/// <param name="SnapshotId">
/// The snapshot that holds the source's current content: the new one when <see cref="SourceCheckOutcome.Changed"/>,
/// the latest succeeded one when <see cref="SourceCheckOutcome.Unchanged"/>, null when the check failed or was busy.
/// </param>
/// <param name="Outcome">What the check found.</param>
/// <param name="ContentHash">That snapshot's content hash; null when the check failed or was busy.</param>
/// <param name="NewItems">
/// Items (feed entries, GitHub releases) whose keys the previous succeeded snapshot didn't list, newest first. On
/// a source's first snapshot every item is new. Empty unless the outcome is Changed.
/// </param>
/// <param name="Error">Why the check failed, or why it was busy.</param>
/// <param name="RetryAfter">For a Busy check, how long the provider asked to wait (a 429's <c>Retry-After</c>), or null.</param>
public sealed record SourceCheckResult(
    Guid SourceId,
    Guid? SnapshotId,
    SourceCheckOutcome Outcome,
    string? ContentHash,
    IReadOnlyList<SourceItem> NewItems,
    string? Error,
    TimeSpan? RetryAfter = null);

/// <summary>An entry a source lists. <see cref="Key"/> is stable across checks (a feed GUID, a release id).</summary>
public sealed record SourceItem(string Key, string? Title, string? Url, DateTimeOffset? PublishedAt, string? Text);

/// <summary>Deletes old snapshots (CONTRACTS C10 retention). The worker runs it daily.</summary>
public interface ISourceSnapshotPruner
{
    /// <summary>
    /// Deletes snapshots older than <c>Sources:SnapshotRetentionDays</c>, or beyond each source's newest
    /// <c>Sources:SnapshotMaxPerSource</c>, always keeping each source's latest 20 and its latest succeeded one.
    /// Returns how many were deleted.
    /// </summary>
    Task<int> PruneAsync(CancellationToken ct = default);
}
