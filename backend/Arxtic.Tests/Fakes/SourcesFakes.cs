using Arxtic.Application.Connectors;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Sources;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.TestSupport;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arxtic.Tests.Fakes;

/// <summary>A workspace's storage without files, only the notes and documents kept as sources of its projects.</summary>
public static class TestStorage
{
    public static WorkspaceStorage Of(ISourceRepository sources, params Project[] projects) =>
        new(TimeProvider.System, new InMemoryDocumentFileRepository(), new InMemoryProjectRepository(projects), sources);
}

public static class TestApi
{
    public static ApiConnector Connector(OutboundHttp http, params string[] allowedHosts) =>
        new(http, TestCredentials.App(), TestOutbound.Allow(allowedHosts), NullLogger<ApiConnector>.Instance);
}

public sealed class InMemorySourceRepository : ISourceRepository
{
    public List<Source> Sources { get; } = [];
    public int SaveCount { get; private set; }

    public InMemorySourceRepository(params Source[] sources) => Sources.AddRange(sources);

    public Task<Source?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Sources.FirstOrDefault(s => s.Id == id));
    public Task<IReadOnlyList<Source>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Source>>(Sources.Where(s => ids.Contains(s.Id)).ToList());
    public Task<IReadOnlyList<Source>> ListByProjectAsync(Guid projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Source>>(Sources.Where(s => s.ProjectId == projectId).ToList());
    public Task<IReadOnlyList<Guid>> ListDueForCheckAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Sources
            .Where(s => s.NextCheckAt is { } next && next <= now.UtcDateTime)
            .OrderBy(s => s.NextCheckAt)
            .Take(limit)
            .Select(s => s.Id)
            .ToList());
    public Task AddAsync(Source source, CancellationToken cancellationToken = default)
    {
        Sources.Add(source);
        return Task.CompletedTask;
    }
    public Task DeleteAsync(Source source, CancellationToken cancellationToken = default)
    {
        Sources.Remove(source);
        return Task.CompletedTask;
    }
    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        SaveCount++;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Hook requests written as the database would hold them: a source someone already holds (a running check) sees
    /// one only after <see cref="ReloadAsync"/>, as with PostgreSQL.
    /// </summary>
    public Dictionary<Guid, DateTime> PendingHooks { get; } = [];

    public Task MarkHookPendingAsync(Guid sourceId, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (!PendingHooks.TryGetValue(sourceId, out var pending) || atUtc > pending)
            PendingHooks[sourceId] = atUtc;
        return Task.CompletedTask;
    }

    public Task<bool> ReloadAsync(Source source, CancellationToken cancellationToken = default)
    {
        if (PendingHooks.Remove(source.Id, out var at))
            source.NoteHookPending(at);
        return Task.FromResult(Sources.Contains(source));
    }
}

public sealed class InMemorySourceSnapshotRepository : ISourceSnapshotRepository
{
    public List<SourceSnapshot> Snapshots { get; } = [];

    public Task<SourceSnapshot?> GetByIdAsync(Guid snapshotId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Snapshots.FirstOrDefault(s => s.Id == snapshotId));
    public Task<SourceSnapshot?> GetLatestSucceededAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Snapshots
            .Where(s => s.SourceId == sourceId && s.Status == SourceSnapshotStatus.Succeeded)
            .OrderByDescending(s => s.FetchedAtUtc)
            .ThenByDescending(s => Snapshots.IndexOf(s))
            .FirstOrDefault());
    public Task<IReadOnlyList<SourceSnapshot>> ListBySourceAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SourceSnapshot>>(Snapshots
            .Where(s => s.SourceId == sourceId)
            .OrderByDescending(s => s.FetchedAtUtc)
            .ThenByDescending(s => Snapshots.IndexOf(s))
            .Take(limit)
            .ToList());
    public Task AddAsync(SourceSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        Snapshots.Add(snapshot);
        return Task.CompletedTask;
    }
    public Task DeleteBySourceAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        Snapshots.RemoveAll(s => s.SourceId == sourceId);
        return Task.CompletedTask;
    }
    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Answers each fetch with the next scripted response (a <see cref="ConnectorFetch"/> or an exception).</summary>
/// <summary>The sources whose readability a check changed, with what they were then.</summary>
public sealed class ReadabilityLog : ISourceReadabilityListener
{
    public List<(Guid SourceId, bool Unreadable)> Changes { get; } = [];

    public Task ReadabilityChangedAsync(Source source, CancellationToken cancellationToken)
    {
        Changes.Add((source.Id, source.IsUnreadable));
        return Task.CompletedTask;
    }
}

public sealed class ScriptedConnector : ISourceConnector
{
    private readonly Queue<Func<ConnectorValidators?, ConnectorFetch>> _responses = new();

    public List<ConnectorValidators?> Validators { get; } = [];
    public string? ConfigError { get; set; }

    public ScriptedConnector Returns(ConnectorFetch fetch) => Returns(() => fetch);

    /// <summary>The answer comes from <paramref name="fetch"/>, which can change something while the source is read.</summary>
    public ScriptedConnector Returns(Func<ConnectorFetch> fetch)
    {
        _responses.Enqueue(_ => fetch());
        return this;
    }

    public ScriptedConnector Throws(Exception exception)
    {
        _responses.Enqueue(_ => throw exception);
        return this;
    }

    public Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
    {
        Validators.Add(previous);
        return Task.FromResult(_responses.Dequeue()(previous));
    }

    public Task<HealthStatus> CheckHealthAsync(Source source, CancellationToken cancellationToken) =>
        Task.FromResult(HealthStatus.Healthy);

    public string? ValidateConfig(string? connectionConfig) => ConfigError;
}

public sealed class FakeConnectorFactory(ISourceConnector? connector = null) : IConnectorFactory
{
    public ISourceConnector Connector { get; } = connector ?? new ScriptedConnector();

    public ISourceConnector GetConnector(ConnectorType type) => Connector;
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}
