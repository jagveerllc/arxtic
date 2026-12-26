namespace Arxtic.Application.LiveSections;

/// <summary>What a project's channel can post about its live sections, and that a weekly report was made (CONTRACTS C47).</summary>
public static class SectionEvents
{
    /// <summary>A section's suggestion, its own or an agent's, waits for review.</summary>
    public const string ChangesWaiting = "changes-waiting";

    /// <summary>A section's update went in directly.</summary>
    public const string Updated = "updated";

    /// <summary>What a Watch section reads changed.</summary>
    public const string Stale = "stale";

    /// <summary>A section's update failed for good.</summary>
    public const string Failing = "failing";

    /// <summary>A document's weekly report was made (C12.4).</summary>
    public const string Report = "report";

    public static readonly IReadOnlyList<string> All = [ChangesWaiting, Updated, Stale, Failing, Report];
}
