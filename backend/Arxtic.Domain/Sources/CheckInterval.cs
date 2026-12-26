namespace Arxtic.Domain.Sources;

/// <summary>How often the schedule checks a source for changes. <see cref="Manual"/> means only when asked.</summary>
public enum CheckInterval
{
    Manual,
    Every15Minutes,
    Hourly,
    Every6Hours,
    Daily,
    Weekly
}

public static class CheckIntervals
{
    /// <summary>The interval's length, or null for <see cref="CheckInterval.Manual"/>.</summary>
    public static TimeSpan? Duration(this CheckInterval interval) => interval switch
    {
        CheckInterval.Every15Minutes => TimeSpan.FromMinutes(15),
        CheckInterval.Hourly => TimeSpan.FromHours(1),
        CheckInterval.Every6Hours => TimeSpan.FromHours(6),
        CheckInterval.Daily => TimeSpan.FromDays(1),
        CheckInterval.Weekly => TimeSpan.FromDays(7),
        _ => null
    };

    /// <summary>The scheduled intervals, shortest first.</summary>
    public static IReadOnlyList<CheckInterval> Scheduled { get; } =
    [
        CheckInterval.Every15Minutes,
        CheckInterval.Hourly,
        CheckInterval.Every6Hours,
        CheckInterval.Daily,
        CheckInterval.Weekly
    ];

    /// <summary>
    /// Whether <paramref name="interval"/> checks less often than, or as often as, <paramref name="other"/>.
    /// <see cref="CheckInterval.Manual"/> is the longest of all.
    /// </summary>
    public static bool IsAtLeast(this CheckInterval interval, CheckInterval other) =>
        (interval.Duration() ?? TimeSpan.MaxValue) >= (other.Duration() ?? TimeSpan.MaxValue);

    /// <summary>The shortest scheduled interval of at least <paramref name="minutes"/>, or Weekly when none is.</summary>
    public static CheckInterval AtLeastMinutes(int minutes) =>
        Scheduled.FirstOrDefault(i => i.Duration()!.Value.TotalMinutes >= minutes, CheckInterval.Weekly);
}
