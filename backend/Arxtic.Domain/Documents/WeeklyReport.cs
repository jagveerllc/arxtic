using Arxtic.Domain.LiveSections;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's weekly report (CONTRACTS C12.4): when a dated copy of it goes into its history, and which members are
/// sent it with what changed since the last one.
/// </summary>
public class WeeklyReport
{
    public const int MaxReaders = 50;

    public Guid DocumentId { get; private set; }
    public DayOfWeek Weekday { get; private set; }
    public TimeOnly Time { get; private set; }
    public string TimeZone { get; private set; } = SectionRhythm.DefaultTimeZone;
    public Guid[] ReaderUserIds { get; private set; } = [];

    /// <summary>When the sweep looks at it next: its next slot, or sooner to try one again that failed.</summary>
    public DateTime NextAt { get; private set; }

    /// <summary>The report that notifications and the project's channel last told of: one that is tried again tells it once.</summary>
    public Guid? ToldVersionId { get; private set; }

    public SectionRhythm Rhythm => new(RhythmKind.Weekly, Time, Weekday, TimeZone);

    private WeeklyReport() { } // For EF Core

    public WeeklyReport(Guid documentId) => DocumentId = documentId;

    /// <param name="rhythm">A weekly one.</param>
    public void Set(SectionRhythm rhythm, IEnumerable<Guid> readerUserIds, DateTime now)
    {
        Weekday = rhythm.Weekday!.Value;
        Time = rhythm.Time!.Value;
        TimeZone = rhythm.TimeZone;
        ReaderUserIds = [.. readerUserIds.Distinct()];
        NextAt = rhythm.NextSlot(now)!.Value;
    }
}

public interface IWeeklyReportRepository
{
    /// <summary>The document's report, tracked; null when it has none.</summary>
    Task<WeeklyReport?> GetAsync(Guid documentId, CancellationToken cancellationToken = default);

    void Add(WeeklyReport report);

    void Remove(WeeklyReport report);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Reports due by <paramref name="now"/>, the longest due first, untracked.</summary>
    Task<IReadOnlyList<WeeklyReport>> ListDueAsync(DateTime now, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a report from one time to look at it to another; false when it was at a different one, because another worker
    /// took it or somebody changed it.
    /// </summary>
    Task<bool> TryMoveAsync(Guid documentId, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>Notes <see cref="WeeklyReport.ToldVersionId"/>.</summary>
    Task SetToldAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default);
}
