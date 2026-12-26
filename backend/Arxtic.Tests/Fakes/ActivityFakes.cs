using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arxtic.Tests.Fakes;

/// <summary>The activity log in memory: entries numbered in the order they were added, as the identity column does.</summary>
public sealed class InMemoryWorkspaceActivityRepository : IWorkspaceActivityRepository
{
    private readonly object _gate = new();
    private readonly List<WorkspaceActivity> _entries = [];
    private long _nextId;

    /// <summary>Set to make every write fail, as an unreachable database would.</summary>
    public bool FailWrites { get; set; }

    public IReadOnlyList<WorkspaceActivity> Entries
    {
        get
        {
            lock (_gate)
                return _entries.ToList();
        }
    }

    public IReadOnlyList<WorkspaceActivity> For(Guid workspaceId) => Entries.Where(e => e.WorkspaceId == workspaceId).ToList();

    public Task AddAsync(WorkspaceActivity entry, CancellationToken cancellationToken = default)
    {
        if (FailWrites)
            throw new InvalidOperationException("The database is unreachable.");
        lock (_gate)
        {
            typeof(WorkspaceActivity).GetProperty(nameof(WorkspaceActivity.Id))!.SetValue(entry, ++_nextId);
            _entries.Add(entry);
        }
        return Task.CompletedTask;
    }

    public Task<ListPage<WorkspaceActivity>> ListAsync(
        Guid workspaceId, IReadOnlyCollection<string>? actions, string? cursor, int? limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_entries
                .Where(e => e.WorkspaceId == workspaceId && (actions is not { Count: > 0 } || actions.Contains(e.Action)))
                .OrderByDescending(e => e.Id)
                .Page(e => e.Id, cursor, limit));
        }
    }

    public Task<int> PruneAsync(DateTime olderThan, int batchSize, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var old = _entries.Where(e => e.OccurredAt < olderThan).OrderBy(e => e.OccurredAt).Take(batchSize).ToList();
            foreach (var entry in old)
                _entries.Remove(entry);
            return Task.FromResult(old.Count);
        }
    }

    /// <summary>A log that writes here, for handlers a test builds by hand.</summary>
    public IWorkspaceActivityLog Log(TimeProvider? time = null) =>
        new WorkspaceActivityLog(this, time ?? TimeProvider.System, NullLogger<WorkspaceActivityLog>.Instance);
}
