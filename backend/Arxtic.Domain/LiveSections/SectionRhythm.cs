using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.LiveSections;

/// <summary>When a section runs after its inputs change.</summary>
public enum RhythmKind
{
    /// <summary>Soon after a change, debounced so a burst of changes makes one run.</summary>
    OnChange,

    /// <summary>At <see cref="SectionRhythm.Time"/> every day, if the inputs changed.</summary>
    Daily,

    /// <summary>At <see cref="SectionRhythm.Time"/> on <see cref="SectionRhythm.Weekday"/>, if the inputs changed.</summary>
    Weekly
}

/// <summary>
/// A section's rhythm: on change, or a daily or weekly slot at a wall-clock time in an IANA time zone. Slots follow
/// the zone's daylight saving rules: a time that doesn't exist on a spring-forward day moves forward by the gap
/// (02:30 becomes 03:30), and a time that happens twice on a fall-back day is the first of the two.
/// </summary>
public sealed record SectionRhythm
{
    public const string DefaultTimeZone = "UTC";

    public RhythmKind Kind { get; }

    /// <summary>The slot's local time; set for Daily and Weekly.</summary>
    public TimeOnly? Time { get; }

    /// <summary>The slot's day; set for Weekly.</summary>
    public DayOfWeek? Weekday { get; }

    /// <summary>An IANA time zone id, such as <c>Europe/Berlin</c>.</summary>
    public string TimeZone { get; }

    /// <exception cref="ArgumentException">A slot without its time or weekday, or a time zone that isn't a known IANA id.</exception>
    public SectionRhythm(RhythmKind kind, TimeOnly? time = null, DayOfWeek? weekday = null, string? timeZone = null)
    {
        if (!Enum.IsDefined(kind))
            throw new RuleException(400, "Unknown rhythm");
        if (kind != RhythmKind.OnChange && time is null)
            throw new RuleException(400, "A daily or weekly rhythm needs a time.");
        if (kind == RhythmKind.Weekly && weekday is null)
            throw new RuleException(400, "A weekly rhythm needs a weekday.");
        if (weekday is { } day && !Enum.IsDefined(day))
            throw new RuleException(400, "Unknown weekday");

        var zone = string.IsNullOrWhiteSpace(timeZone) ? DefaultTimeZone : timeZone.Trim();
        if (!IsKnownTimeZone(zone))
            throw new RuleException(400, $"'{zone}' isn't a known IANA time zone.");

        Kind = kind;
        Time = kind == RhythmKind.OnChange ? null : time;
        Weekday = kind == RhythmKind.Weekly ? weekday : null;
        TimeZone = zone;
    }

    public static SectionRhythm OnChange(string? timeZone = null) => new(RhythmKind.OnChange, timeZone: timeZone);

    /// <summary>Whether <paramref name="id"/> is an IANA time zone id this server knows.</summary>
    public static bool IsKnownTimeZone(string? id) =>
        !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId;

    /// <summary>
    /// The latest slot at or before <paramref name="nowUtc"/>, in UTC; null for <see cref="RhythmKind.OnChange"/>.
    /// </summary>
    public DateTime? LatestSlot(DateTime nowUtc)
    {
        if (Kind == RhythmKind.OnChange || Time is not { } time)
            return null;

        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        var step = Kind == RhythmKind.Weekly ? 7 : 1;
        var day = Kind == RhythmKind.Weekly
            ? today.AddDays(-(((int)today.DayOfWeek - (int)Weekday!.Value + 7) % 7))
            : today;

        // At most two steps back: today's slot (or this week's) may still be ahead.
        for (var i = 0; i < 3; i++, day = day.AddDays(-step))
        {
            var slot = ToUtc(day.ToDateTime(time), zone);
            if (slot <= now)
                return slot;
        }
        return null;
    }

    /// <summary>
    /// The first slot at or after <paramref name="fromUtc"/>, in UTC; null for <see cref="RhythmKind.OnChange"/>.
    /// </summary>
    public DateTime? NextSlot(DateTime fromUtc)
    {
        if (Kind == RhythmKind.OnChange || Time is not { } time)
            return null;

        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var from = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(from, zone));
        var step = Kind == RhythmKind.Weekly ? 7 : 1;
        if (Kind == RhythmKind.Weekly)
            day = day.AddDays(((int)Weekday!.Value - (int)day.DayOfWeek + 7) % 7);

        // At most two steps on: this day's (or week's) slot may already have passed.
        for (var i = 0; i < 3; i++, day = day.AddDays(step))
        {
            var slot = ToUtc(day.ToDateTime(time), zone);
            if (slot >= from)
                return slot;
        }
        return null;
    }

    /// <summary>
    /// A local wall-clock time as UTC. In a spring-forward gap the offset from before the gap applies, which moves
    /// the time forward by the gap; of the two instants of a fall-back hour, the first (the larger offset).
    /// </summary>
    internal static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        var utc = DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);

        // In negative-DST zones such as Dublin, IsInvalidTime can miss a spring gap. If the
        // chosen offset maps us back before the requested time, advance by the gap.
        var roundTrip = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        return roundTrip < local ? utc + (local - roundTrip) : utc;
    }
}
