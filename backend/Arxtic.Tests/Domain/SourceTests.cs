using Arxtic.Domain.Sources;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Domain;

public class SourceTests
{
    private static readonly Guid ValidProjectId = Guid.NewGuid();

    [Fact]
    public void Constructor_ValidInput_CreatesSource()
    {
        var source = new Source(ValidProjectId, ConnectorType.GitHub, "My Repo", "{\"repo\":\"org/repo\"}");

        source.Id.Should().NotBeEmpty();
        source.ProjectId.Should().Be(ValidProjectId);
        source.ConnectorType.Should().Be(ConnectorType.GitHub);
        source.Name.Should().Be("My Repo");
        source.ConnectionConfig.Should().Be("{\"repo\":\"org/repo\"}");
        source.HealthStatus.Should().Be(HealthStatus.Unknown);
        source.LastFetchedAtUtc.Should().BeNull();
    }

    [Fact]
    public void Constructor_EmptyProjectId_Throws()
    {
        var act = () => new Source(Guid.Empty, ConnectorType.Manual, "Name");

        act.Should().Throw<ArgumentException>().WithParameterName("projectId");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_EmptyName_Throws(string? name)
    {
        var act = () => new Source(ValidProjectId, ConnectorType.Manual, name!);

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void Constructor_NameTooLong_Throws()
    {
        var act = () => new Source(ValidProjectId, ConnectorType.Manual, new string('a', 201));

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void UpdateConnectionConfig_Updates()
    {
        var source = new Source(ValidProjectId, ConnectorType.Api, "API");

        source.UpdateConnectionConfig("{\"url\":\"https://example.com\"}");

        source.ConnectionConfig.Should().Be("{\"url\":\"https://example.com\"}");
    }
    [Fact]
    public void RecordCheck_AfterAHookDuringTheCheck_LeavesTheSourceDueAtOnce()
    {
        var source = new Source(ValidProjectId, ConnectorType.WebPage, "Page", checkInterval: CheckInterval.Daily);
        var startedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);
        source.NoteHookPending(startedAt.AddSeconds(3));
        source.NoteHookPending(startedAt.AddSeconds(1));

        source.HookPendingAt.Should().Be(startedAt.AddSeconds(3), "the latest request is kept");
        source.RecordCheck(startedAt, error: null, changed: false, TimeSpan.FromDays(1));

        source.NextCheckAt.Should().Be(startedAt);
        source.HookPendingAt.Should().Be(startedAt.AddSeconds(3), "kept, so the next check knows a hook reported a change");

        source.RecordCheck(startedAt.AddMinutes(1), error: null, changed: false, TimeSpan.FromDays(1));
        source.NextCheckAt.Should().Be(startedAt.AddMinutes(1).AddDays(1));
    }

    [Fact]
    public void RecordCheck_AHookFromBeforeTheCheckStarted_ChangesNothing()
    {
        var source = new Source(ValidProjectId, ConnectorType.WebPage, "Page", checkInterval: CheckInterval.Manual);
        var startedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);
        source.NoteHookPending(startedAt.AddSeconds(-1));

        source.RecordCheck(startedAt, error: "The source answered 500.", changed: false, nextCheckIn: null);

        source.NextCheckAt.Should().BeNull("the check saw that hook's change");
    }

    [Fact]
    public void RecordCheck_AManualSource_IsDueAgainAfterAHookDuringTheCheck()
    {
        var source = new Source(ValidProjectId, ConnectorType.WebPage, "Page", checkInterval: CheckInterval.Manual);
        var startedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);
        source.NoteHookPending(startedAt.AddSeconds(1));

        source.RecordCheck(startedAt, error: null, changed: true, nextCheckIn: null);

        source.NextCheckAt.Should().Be(startedAt);
    }
}
