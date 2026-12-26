using Arxtic.Application.Documents.Collab;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Collab;

/// <summary>
/// A revocation, or the disconnect after a trash or restore, that the collab service didn't answer is retried in the
/// background with backoff; a refusal isn't, and the last failure is an error in the log.
/// </summary>
public class CollabRetriesTests
{
    private static readonly TimeSpan[] Quick = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(5), 6)];
    private readonly FakeCollabClient _collab = new();
    private readonly ListLogger<CollabRetries> _logs = new();
    private readonly Guid _workspace = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();

    [Fact]
    public void TheDefaultBackoff_LastsAboutTwoMinutes()
    {
        CollabRetries.DefaultDelays.Should().BeInAscendingOrder();
        CollabRetries.DefaultDelays.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().BeCloseTo(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnUnansweredRevocation_IsRetried_UntilItGoesThrough()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        _collab.FailuresLeft = 3; // the call itself and two retries
        var retries = Retries();

        await Revocations(retries).RevokeAsync(_workspace, _user);
        await retries.IdleAsync();

        _collab.Attempts.Should().Be(4);
        _collab.Calls.Should().Equal($"disconnect-user {_workspace} {_user}");
        _logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information && e.Message.Contains("succeeded on retry 3"));
        _logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task ARevocationThatKeepsFailing_IsAnErrorAfterTheLastRetry()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        var retries = Retries();

        await Revocations(retries).RevokeAsync(_workspace, _user);
        await retries.IdleAsync();

        _collab.Attempts.Should().Be(1 + Quick.Length);
        _logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(e =>
            e.Level == LogLevel.Error && e.Message.Contains("Gave up revoking user") && e.Message.Contains("can't be reached"));
    }

    [Fact]
    public async Task ARefusal_OrNoCollabService_IsNotRetried()
    {
        _collab.Failure = new CollabRequestException(CollabErrorKind.InvalidRequest, 400, "bad id");
        var retries = Retries();
        await Revocations(retries).RevokeAsync(_workspace, _user);

        _collab.Failure = CollabUnavailableException.NotConfigured("Collab:Url");
        await Revocations(retries).RevokeAsync(_workspace, _user);
        await retries.IdleAsync();

        _collab.Attempts.Should().Be(2, "one call each, no retries");
        _logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task TheDisconnectAfterATrashOrRestore_IsRetriedToo()
    {
        var document = Guid.NewGuid();
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        _collab.FailuresLeft = 1;
        var retries = Retries();

        var changedAt = DateTimeOffset.UtcNow.AddSeconds(-3);
        await _collab.TryDisconnectAsync(document, changedAt, retries, NullLogger.Instance, default);
        await retries.IdleAsync();

        _collab.Calls.Should().Equal($"disconnect {document}");
        _collab.IssuedBefore.Should().Equal([changedAt], "the retry sends the time of the change, not of the retry");
    }

    [Fact]
    public async Task ARetriedRevocation_SendsTheTimeOfTheChange()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        _collab.FailuresLeft = 2;
        var retries = Retries();
        var changedAt = new DateTimeOffset(2026, 11, 6, 6, 36, 33, 354, TimeSpan.Zero);

        await Revocations(retries, new FixedTime(changedAt)).RevokeAsync(_workspace, _user);
        await retries.IdleAsync();

        _collab.IssuedBefore.Should().Equal([changedAt]);
    }

    [Fact]
    public async Task StoppingTheProcess_EndsTheRetries()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        var retries = TestCollabRetries.Over(_collab, _logs, TimeSpan.FromMinutes(5));

        await Revocations(retries).RevokeAsync(_workspace, _user);
        retries.Dispose();
        await retries.IdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        _collab.Attempts.Should().Be(1);
        _logs.Entries.Should().BeEmpty("a retry cut short by shutdown isn't a failure to report");
    }

    [Fact]
    public async Task RepeatedFailuresForOneTarget_ShareOneRetry()
    {
        var document = Guid.NewGuid();
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        var retries = Retries();

        // Trash and restore, again and again, while the collab service is down.
        for (var i = 0; i < 10; i++)
            await _collab.TryDisconnectAsync(document, DateTimeOffset.UtcNow, retries, NullLogger.Instance, default);
        retries.Pending.Should().Be(1);
        await retries.IdleAsync();

        _collab.Attempts.Should().Be(10 + Quick.Length, "ten calls, then one retry chain for the document");
        _logs.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task AtMostSoManyTargets_AreRetried_AndHittingTheCapIsLogged()
    {
        _collab.Failure = new CollabUnavailableException("The collab service can't be reached.");
        var retries = TestCollabRetries.Over(_collab, _logs, maxPending: 3, TimeSpan.FromMinutes(5));

        for (var i = 0; i < 5; i++)
            await _collab.TryDisconnectAsync(Guid.NewGuid(), DateTimeOffset.UtcNow, retries, NullLogger.Instance, default);

        retries.Pending.Should().Be(3);
        _logs.Entries.Where(e => e.Level == LogLevel.Warning).Should().HaveCount(2)
            .And.OnlyContain(e => e.Message.Contains("3 collab retries of its kind are already pending"));

        // Revocations have room of their own: document churn doesn't use it up.
        await Revocations(retries).RevokeAsync(_workspace, _user);
        retries.Pending.Should().Be(4);
        _logs.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(2);
        retries.Dispose();
        await retries.IdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        retries.Pending.Should().Be(0);
    }

    private CollabRetries Retries() => TestCollabRetries.Over(_collab, _logs, Quick);

    private CollabRevocations Revocations(CollabRetries retries, TimeProvider? time = null) => new(
        _collab, retries,
        Options.Create(new CollabOptions { Url = "http://collab:8080", InternalSecret = new string('i', 32), TokenSecret = new string('t', 32) }),
        NullLogger<CollabRevocations>.Instance,
        time ?? TimeProvider.System);

    /// <summary>A clock stopped at <paramref name="now"/> (only for the time a revocation reads).</summary>
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
