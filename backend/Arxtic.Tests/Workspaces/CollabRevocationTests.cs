using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Workspaces;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Workspaces;

/// <summary>
/// Changes that take someone's collab access away revoke it (CONTRACTS C7, Revocation). Best effort: a collab failure
/// never fails the change.
/// </summary>
public class CollabRevocationTests
{
    private readonly Guid _workspace = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _guest = Guid.NewGuid();
    private readonly FakeCollabClient _collab = new();
    private readonly ListLogger _logs = new();

    [Fact]
    public async Task EveryoneNamed_IsDisconnected()
    {
        await Revocations().RevokeAsync(_workspace, [_member, _guest]);

        _collab.Calls.Should().BeEquivalentTo($"disconnect-user {_workspace} {_member}", $"disconnect-user {_workspace} {_guest}");
    }

    [Fact]
    public async Task ACollabFailure_IsOnlyAWarning()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");

        await Revocations().RevokeAsync(_workspace, _member);

        _logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(
            e => e.Level == LogLevel.Warning && e.Message.Contains("can't be reached"));
    }

    [Fact]
    public async Task WithoutACollabService_TheFailureIsOnlyDebug()
    {
        _collab.Failure = CollabUnavailableException.NotConfigured("Collab:Url");

        await Revocations(configured: false).RevokeAsync(_workspace, _member);

        _logs.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    public async Task AnyException_IsSwallowed()
    {
        _collab.Failure = new InvalidOperationException("bug");

        await Revocations().Invoking(r => r.RevokeAsync(_workspace, [_member, _guest, _member])).Should().NotThrowAsync();
        _logs.Entries.Should().HaveCount(2, "each distinct user is tried once");
    }

    [Theory]
    [InlineData(WorkspaceRole.Owner, null, true)]
    [InlineData(WorkspaceRole.Viewer, null, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceRole.Admin, false)]
    [InlineData(WorkspaceRole.Owner, WorkspaceRole.Viewer, true)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceRole.Viewer, false)]
    public void LosesCollabAccess_IsLosingEditRightsOrMembership(WorkspaceRole from, WorkspaceRole? to, bool expected) =>
        CollabRevocations.LosesCollabAccess(from, to).Should().Be(expected);

    private CollabRevocations Revocations(bool configured = true) => new(
        _collab,
        TestCollabRetries.Over(_collab),
        Options.Create(configured
            ? new CollabOptions { Url = "http://collab:8080", InternalSecret = new string('i', 32), TokenSecret = new string('t', 32) }
            : new CollabOptions()),
        _logs,
        TimeProvider.System);

    private sealed class ListLogger : ILogger<CollabRevocations>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>A collab service that hangs holds a membership change for about the revocation timeout, no longer.</summary>
public class CollabRevocationTimeoutTests
{
    [Fact]
    public async Task ACallThatNeverAnswers_IsDroppedAfterTheTimeout()
    {
        var collab = new HangingCollabClient();
        var revocations = Revocations(collab);
        var workspace = Guid.NewGuid();
        var users = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await revocations.RevokeAsync(workspace, users);
        clock.Stop();

        clock.Elapsed.Should().BeGreaterThanOrEqualTo(CollabRevocations.DefaultTimeout - TimeSpan.FromMilliseconds(100));
        clock.Elapsed.Should().BeLessThan(CollabRevocations.DefaultTimeout + TimeSpan.FromSeconds(2),
            "five hanging calls run together, each within the timeout");
        collab.Started.Should().Be(5);
        collab.TokenCanceled.Should().Be(5, "each call's own token is cancelled at the limit");
    }

    private static CollabRevocations Revocations(ICollabClient collab) => new(
        collab,
        TestCollabRetries.Over(collab),
        Options.Create(new CollabOptions { Url = "http://collab:8080", InternalSecret = new string('i', 32), TokenSecret = new string('t', 32) }),
        NullLogger<CollabRevocations>.Instance,
        TimeProvider.System);
}
