using Arxtic.Application.Entitlements;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Workspaces;
using Xunit;

namespace Arxtic.Tests.Sources;

public class CheckIntervalTests
{
    [Theory]
    [InlineData(1, CheckInterval.Every15Minutes)]
    [InlineData(15, CheckInterval.Every15Minutes)]
    [InlineData(16, CheckInterval.Hourly)]
    [InlineData(60, CheckInterval.Hourly)]
    [InlineData(61, CheckInterval.Every6Hours)]
    [InlineData(1440, CheckInterval.Daily)]
    [InlineData(10080, CheckInterval.Weekly)]
    [InlineData(99999, CheckInterval.Weekly)]
    public void AtLeastMinutes_RoundsUpToAnInterval(int minutes, CheckInterval expected)
    {
        CheckIntervals.AtLeastMinutes(minutes).Should().Be(expected);
    }

    [Fact]
    public void Manual_IsLongerThanEveryScheduledInterval()
    {
        CheckInterval.Manual.IsAtLeast(CheckInterval.Weekly).Should().BeTrue();
        CheckInterval.Weekly.IsAtLeast(CheckInterval.Manual).Should().BeFalse();
        CheckInterval.Manual.Duration().Should().BeNull();
        CheckInterval.Every6Hours.Duration().Should().Be(TimeSpan.FromHours(6));
    }

    [Fact]
    public void Floor_IsTheServerSetting_WithoutAPlanLimit()
    {
        var floor = CheckIntervalFloor.For(new SourcesOptions { MinCheckInterval = CheckInterval.Hourly }, null);

        floor.Should().Be(new CheckIntervalFloor(CheckInterval.Hourly, SetByPlan: false));
        floor.Apply(CheckInterval.Every15Minutes).Should().Be(CheckInterval.Hourly);
        floor.Apply(CheckInterval.Daily).Should().Be(CheckInterval.Daily);
        floor.Apply(CheckInterval.Manual).Should().Be(CheckInterval.Manual);
    }

    [Fact]
    public void Floor_IsThePlanLimit_WhenItIsLonger()
    {
        var plan = Plan(360);

        CheckIntervalFloor.For(new SourcesOptions(), plan).Should().Be(new CheckIntervalFloor(CheckInterval.Every6Hours, SetByPlan: true));
        CheckIntervalFloor.For(new SourcesOptions { MinCheckInterval = CheckInterval.Daily }, plan)
            .Should().Be(new CheckIntervalFloor(CheckInterval.Daily, SetByPlan: false));
        CheckIntervalFloor.For(new SourcesOptions(), Plan(0)).Minimum.Should().Be(CheckInterval.Every15Minutes);
        CheckIntervalFloor.For(new SourcesOptions(), Plan(null)).Minimum.Should().Be(CheckInterval.Every15Minutes);
    }

    [Fact]
    public void Require_RefusesAShorterInterval_WithTheMinimumAndAnUpgradeLinkWhenThePlanSetsIt()
    {
        var floor = CheckIntervalFloor.For(new SourcesOptions(), Plan(60));

        var act = () => floor.Require(CheckInterval.Every15Minutes);

        var problem = act.Should().Throw<CheckIntervalTooShortException>().Which;
        problem.Status.Should().Be(422);
        problem.Code.Should().Be("check-interval-too-short");
        problem.Extensions["minimum"].Should().Be("Hourly");
        problem.Extensions["checkInterval"].Should().Be("Every15Minutes");
        problem.LinkKeys.Should().Equal("upgrade");
        problem.Message.Should().Contain("hourly");
        floor.Invoking(f => f.Require(CheckInterval.Hourly)).Should().NotThrow();
        floor.Invoking(f => f.Require(CheckInterval.Manual)).Should().NotThrow();
    }

    [Fact]
    public void Require_WhenTheServerSetsTheFloor_OffersNoUpgrade()
    {
        var floor = CheckIntervalFloor.For(new SourcesOptions { MinCheckInterval = CheckInterval.Daily }, null);

        floor.Invoking(f => f.Require(CheckInterval.Hourly))
            .Should().Throw<CheckIntervalTooShortException>().Which.LinkKeys.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CheckInterval.Manual, 90, 2 * 1024 * 1024, "ua", "MinCheckInterval")]
    [InlineData(CheckInterval.Hourly, 0, 2 * 1024 * 1024, "ua", "SnapshotRetentionDays")]
    [InlineData(CheckInterval.Hourly, 90, 1000, "ua", "MaxBytes")]
    [InlineData(CheckInterval.Hourly, 90, 2 * 1024 * 1024, " ", "UserAgent")]
    [InlineData(CheckInterval.Hourly, 90, 2 * 1024 * 1024, "a\nb", "UserAgent")]
    public void OptionsValidator_RejectsBadValues(CheckInterval min, int retention, int maxBytes, string userAgent, string key)
    {
        var options = new SourcesOptions
        {
            MinCheckInterval = min,
            SnapshotRetentionDays = retention,
            WebPage = new WebPageSourceOptions { MaxBytes = maxBytes, UserAgent = userAgent }
        };

        var result = new SourcesOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(key);
    }

    [Fact]
    public void OptionsValidator_AcceptsTheDefaults()
    {
        new SourcesOptionsValidator().Validate(null, new SourcesOptions()).Succeeded.Should().BeTrue();
    }

    private static WorkspaceEntitlements Plan(int? minutes) => WorkspaceEntitlements.Read(
        minutes is { } floor ? TestWorkspaces.Limited(EntitlementKeys.Limits.MinCheckInterval, floor) : TestWorkspaces.Everything, DateTimeOffset.UtcNow);
}
