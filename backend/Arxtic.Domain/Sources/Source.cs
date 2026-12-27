using Jagveer.Platform.Contracts.Problems;
using System;

namespace Arxtic.Domain.Sources;

/// <summary>
/// Aggregate root representing a data source connected to a project.
/// Each source has a connector type that determines how data is fetched.
/// </summary>
public class Source
{
    public Guid Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public ConnectorType ConnectorType { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? ConnectionConfig { get; private set; }
    public HealthStatus HealthStatus { get; private set; }

    /// <summary>When the source was last checked, whether it could be read or not.</summary>
    public DateTime? LastFetchedAtUtc { get; private set; }

    /// <summary>When a check last could read it.</summary>
    public DateTime? LastReadAtUtc { get; private set; }

    /// <summary>
    /// Whether the check that last could read it needed no token and no account, so anybody can. Only a GitHub source says so: a
    /// repository's name may be shown to people outside the workspace only then.
    /// </summary>
    public bool ReadOpenly { get; private set; }

    /// <summary>Why the last check couldn't read it, in a sentence for people; null once one could.</summary>
    public string? LastError { get; private set; }

    /// <summary>How many checks in a row couldn't read it.</summary>
    public int FailedChecks { get; private set; }

    /// <summary>
    /// The sections that read it can't be called up to date: no check ever read it, or two in a row couldn't. One
    /// failed check may be a passing outage, and the next one comes soon (<see cref="RetryFailedAfter"/>).
    /// </summary>
    public bool IsUnreadable => LastError is not null && (LastReadAtUtc is null || FailedChecks >= 2);
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>How often the schedule checks the source. The floor in force may make it check less often.</summary>
    public CheckInterval CheckInterval { get; private set; } = CheckInterval.Daily;

    /// <summary>
    /// When the schedule should check the source next; null means never on its own (a manual interval).
    /// A new source, and one whose connection settings change, is due at once.
    /// </summary>
    public DateTime? NextCheckAt { get; private set; }

    /// <summary>When a check last found changed content.</summary>
    public DateTime? LastChangedAt { get; private set; }

    /// <summary>
    /// When a hook last asked for a check while one was running (CONTRACTS C32 rule 4). A check that started before
    /// then leaves the source due at once (<see cref="RecordCheck"/>), so the hook isn't lost.
    /// </summary>
    public DateTime? HookPendingAt { get; private set; }

    public const int MaxErrorLength = 500;

    /// <summary>
    /// A source that couldn't be read is checked again this soon, then after twice as long each time, until that is its
    /// own interval.
    /// </summary>
    public static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(1);

    private Source() { } // For EF Core

    public Source(
        Guid projectId,
        ConnectorType connectorType,
        string name,
        string? connectionConfig = null,
        CheckInterval checkInterval = CheckInterval.Daily)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required", nameof(projectId));
        if (string.IsNullOrWhiteSpace(name))
            throw new RuleException(400, "Name is required");
        if (name.Length > 200)
            throw new RuleException(400, "Name must be 200 characters or less");
        if (!Enum.IsDefined(checkInterval))
            throw new RuleException(400, "Unknown check interval");

        Id = Guid.NewGuid();
        ProjectId = projectId;
        ConnectorType = connectorType;
        Name = name.Trim();
        ConnectionConfig = connectionConfig;
        HealthStatus = HealthStatus.Unknown;
        LastFetchedAtUtc = null;
        CreatedAtUtc = DateTime.UtcNow;
        UpdatedAtUtc = CreatedAtUtc;
        CheckInterval = checkInterval;
        NextCheckAt = CreatedAtUtc;
    }

    public void UpdateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new RuleException(400, "Name is required");
        if (name.Length > 200)
            throw new RuleException(400, "Name must be 200 characters or less");

        Name = name.Trim();
        UpdatedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Replaces the connection settings. When they differ from the current ones the source is due for a check at
    /// once, whatever its interval, and true is returned.
    /// </summary>
    public bool UpdateConnectionConfig(string? connectionConfig)
    {
        UpdatedAtUtc = DateTime.UtcNow;
        if (string.Equals(ConnectionConfig, connectionConfig, StringComparison.Ordinal))
            return false;

        ConnectionConfig = connectionConfig;
        NextCheckAt = UpdatedAtUtc;
        ReadOpenly = false;
        return true;
    }

    /// <summary>
    /// Changes the interval. The next check moves to one interval after the last fetch (or now, if that has
    /// passed); a manual interval has no next check unless one is already due.
    /// </summary>
    public void UpdateCheckInterval(CheckInterval checkInterval, DateTime nowUtc)
    {
        if (!Enum.IsDefined(checkInterval))
            throw new RuleException(400, "Unknown check interval");
        if (checkInterval == CheckInterval)
            return;

        CheckInterval = checkInterval;
        UpdatedAtUtc = nowUtc;

        var dueNow = NextCheckAt is { } next && next <= nowUtc;
        if (dueNow)
            return;

        NextCheckAt = checkInterval.Duration() is { } length
            ? Max((LastFetchedAtUtc ?? nowUtc) + length, nowUtc)
            : null;
    }

    /// <summary>
    /// Records a check that started at <paramref name="checkedAtUtc"/>, with why it couldn't read the source
    /// (<paramref name="error"/>), and schedules the next one <paramref name="nextCheckIn"/> later, or sooner after a
    /// failure (null: not on a schedule). <paramref name="openly"/> is for <see cref="ReadOpenly"/>. When a hook asked for a check after this one
    /// started (<see cref="HookPendingAt"/>), the source is due at once instead. The request stays, so the next check
    /// knows a hook reported a change since this one (it is later than <see cref="LastFetchedAtUtc"/>); once that check
    /// starts, it is older and means nothing.
    /// </summary>
    public void RecordCheck(DateTime checkedAtUtc, string? error, bool changed, TimeSpan? nextCheckIn, bool openly = false)
    {
        LastFetchedAtUtc = checkedAtUtc;
        if (error is null)
        {
            ReadOpenly = openly;
            (HealthStatus, LastError, FailedChecks, LastReadAtUtc) = (HealthStatus.Healthy, null, 0, checkedAtUtc);
            if (changed)
                LastChangedAt = checkedAtUtc;
        }
        else
        {
            (HealthStatus, FailedChecks) = (HealthStatus.Unhealthy, FailedChecks + 1);
            LastError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
            var retryIn = RetryFailedAfter * Math.Pow(2, Math.Min(FailedChecks - 1, 10));
            if (nextCheckIn > retryIn)
                nextCheckIn = retryIn;
        }
        NextCheckAt = nextCheckIn is { } length ? checkedAtUtc + length : null;
        if (HookPendingAt is { } pending && pending > checkedAtUtc)
            NextCheckAt = checkedAtUtc;
    }

    /// <summary>A hook asked for a check at <paramref name="atUtc"/> while one was running (CONTRACTS C32 rule 4).</summary>
    public void NoteHookPending(DateTime atUtc)
    {
        if (HookPendingAt is not { } pending || atUtc > pending)
            HookPendingAt = atUtc;
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
