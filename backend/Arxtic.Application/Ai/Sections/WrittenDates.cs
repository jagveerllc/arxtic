using System.Globalization;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// Finds given dates in a text, however they are written: <c>2026-12-08 14:30</c>, <c>8.12.2026</c>, <c>12/8/2026</c>,
/// <c>8 December 2026</c>, <c>Dec 8, 2026</c>, <c>8. Dezember</c>, <c>8 de diciembre de 2026</c>, <c>December 2026</c>.
/// Months are known by their full name in every language .NET knows, and by the English short one.
/// </summary>
internal static partial class WrittenDates
{
    /// <summary>
    /// <paramref name="text"/> without the places that say one of <paramref name="dates"/>, as far as each place gives the
    /// year, day and time. A date that differs in one of them stays, and so does a number that only equals a part of one.
    /// </summary>
    public static string Without(string text, IReadOnlyCollection<DateTime> dates)
    {
        if (dates.Count == 0)
            return text;
        // Consume a candidate once, even if its day is wrong. A second pass must not erase just
        // the month and year of a longer date. A comparator or a price still needs its own support.
        return Date().Replace(text, match => Figures.SymbolBefore(text, match.Index) is null &&
            dates.Any(date => Says(match, date)) ? " " : match.Value);
    }

    private static bool Says(Match match, DateTime date)
    {
        int? Number(string group) => match.Groups[group] is { Success: true } g ? int.Parse(g.Value, CultureInfo.InvariantCulture) : null;
        if ((Number("year") ?? date.Year) != date.Year || (Number("hour") ?? date.Hour) != date.Hour || (Number("minute") ?? date.Minute) != date.Minute)
            return false;
        if (match.Groups["name"] is { Success: true } name)
        {
            // Neutral cultures include ordinary words such as "out", "here" and "march".
            // Punctuation alone does not disambiguate these ("They ruled 5 out.").
            // Keep ordinary localized dates such as "le 15 décembre." at a phrase boundary.
            if (!match.Groups["year"].Success && char.IsLower(name.Value[0]) &&
                (name.Value is "may" or "out" or "here" or "march" || !match.Groups["boundary"].Success))
                return false;
            return (Number("day") ?? date.Day) == date.Day && Months.TryGetValue(name.Value, out var months) && months.Contains(date.Month);
        }
        // 12/8 and 8/12: the order is the writer's, and both are read.
        var (first, second) = (Number("first"), Number("second"));
        return (first == date.Month && second == date.Day) || (match.Groups["last"].Success && first == date.Day && second == date.Month);
    }

    private static readonly Dictionary<string, HashSet<int>> Months = MonthNames();

    private static Dictionary<string, HashSet<int>> MonthNames()
    {
        var months = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        void Add(string[] names)
        {
            for (var month = 1; month <= 12; month++)
            {
                if (!months.TryGetValue(names[month - 1], out var known))
                    months[names[month - 1]] = known = [];
                known.Add(month);
            }
        }
        Add(CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames);
        Add(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames);
        months["Sept"] = [9];
        foreach (var format in CultureInfo.GetCultures(CultureTypes.NeutralCultures).Select(c => c.DateTimeFormat).Where(f => f.Calendar is GregorianCalendar))
        {
            Add(format.MonthNames);
            Add(format.MonthGenitiveNames);
        }
        return months;
    }

    private const string Space = TextNormalization.WhitespaceClass;
    private const string Start = @"(?<![\p{L}\p{M}\p{N}]|[0-9][-/.,])";
    private const string End = @"(?![\p{L}\p{M}\p{N}]|[-/.,][0-9])";
    private const string Name = @"(?<name>\p{L}[\p{L}\p{M}]{2,})";

    private const string Numeric = "(?:(?<year>[0-9]{4})(?<by>[-/.])(?<first>[0-9]{1,2})\\k<by>(?<second>[0-9]{1,2})"
        + "|(?<first>[0-9]{1,2})(?<by>[-/.])(?<second>[0-9]{1,2})\\k<by>(?<last>(?<year>[0-9]{4})))(?:,?" + Space + "+(?<hour>[0-9]{1,2}):(?<minute>[0-9]{2}))?" + End;

    private const string DayFirst = "(?<day>[0-9]{1,2})(?:st|nd|rd|th|er|[.º])?" + Space + "+(?:(?:of|de)" + Space + "+)?" + Name + End
        + "\\.?(?:,?" + Space + "+(?:del?" + Space + "+)?(?<year>[0-9]{4})" + End + ")?";

    private const string MonthFirst = Name + "\\.?" + Space + "+(?<day>[0-9]{1,2})(?:st|nd|rd|th)?"
        + "(?:,?" + Space + "+(?<year>[0-9]{4})" + End + "|(?=" + Space + "*(?:$|[\\r\\n)\\]*_|:;,.\u2013\u2014-](?![0-9]))))";

    private const string MonthAndYear = Name + "\\.?" + Space + "+(?:de" + Space + "+)?(?<year>[0-9]{4})" + End;

    [GeneratedRegex(Start + "(?:" + Numeric + "|" + DayFirst + "|" + MonthFirst + "|" + MonthAndYear + ")"
        + "(?<boundary>(?=" + Space + @"*(?:$|[.,;:!?|)\]])))?")]
    private static partial Regex Date();
}
