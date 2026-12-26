using Arxtic.Application.Common;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Workspaces;

namespace Arxtic.Application.Sources;

/// <summary>
/// The shortest interval a workspace's sources may use: the larger of <c>Sources:MinCheckInterval</c> and the
/// plan's <c>min_check_interval</c> (minutes, rounded up to an interval).
/// </summary>
public sealed record CheckIntervalFloor(CheckInterval Minimum, bool SetByPlan)
{
    public static CheckIntervalFloor For(SourcesOptions options, WorkspaceEntitlements? entitlements)
    {
        var server = options.MinCheckInterval;
        if (entitlements?.Limit(EntitlementKeys.Limits.MinCheckInterval) is not { } minutes || minutes <= 0)
            return new CheckIntervalFloor(server, SetByPlan: false);

        var plan = CheckIntervals.AtLeastMinutes(minutes);
        return plan.IsAtLeast(server) && plan != server
            ? new CheckIntervalFloor(plan, SetByPlan: true)
            : new CheckIntervalFloor(server, SetByPlan: false);
    }

    /// <summary>The interval a source checks at: its own, or the floor when that is longer. Manual stays manual.</summary>
    public CheckInterval Apply(CheckInterval requested) =>
        requested == CheckInterval.Manual || requested.IsAtLeast(Minimum) ? requested : Minimum;

    /// <summary>Throws 422 <c>check-interval-too-short</c> when <paramref name="requested"/> is shorter than the floor.</summary>
    public void Require(CheckInterval requested)
    {
        if (Apply(requested) != requested)
            throw new CheckIntervalTooShortException(requested, this);
    }
}

/// <summary>
/// 422 <c>check-interval-too-short</c>: the interval is shorter than the floor. Carries <c>minimum</c> (an interval
/// name) and, when the plan sets the floor, <c>links.upgrade</c>.
/// </summary>
public sealed class CheckIntervalTooShortException : ProblemException
{
    public CheckIntervalTooShortException(CheckInterval requested, CheckIntervalFloor floor)
        : base(
            "check-interval-too-short",
            422,
            "Check interval too short",
            floor.SetByPlan
                ? $"This workspace's plan checks sources at most {Describe(floor.Minimum)}. Choose a longer interval or upgrade."
                : $"Sources can be checked at most {Describe(floor.Minimum)} on this server.")
    {
        Minimum = floor.Minimum;
        LinkKeys = floor.SetByPlan ? ["upgrade"] : [];
        Extensions = new Dictionary<string, object?>
        {
            ["checkInterval"] = requested.ToString(),
            ["minimum"] = floor.Minimum.ToString()
        };
    }

    public CheckInterval Minimum { get; }

    private static string Describe(CheckInterval interval) => interval switch
    {
        CheckInterval.Every15Minutes => "every 15 minutes",
        CheckInterval.Hourly => "hourly",
        CheckInterval.Every6Hours => "every 6 hours",
        CheckInterval.Daily => "daily",
        CheckInterval.Weekly => "weekly",
        _ => interval.ToString()
    };
}
