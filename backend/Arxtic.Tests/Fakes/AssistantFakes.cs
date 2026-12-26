using Arxtic.Application.Common;
using Arxtic.Domain.Assistant;

namespace Arxtic.Tests.Fakes;

/// <summary>
/// The assistant's runs in memory. Like the database, a save of a run that another scope finished meanwhile (a cancel,
/// the stale clean-up) is a conflict: the run is "reloaded" (its status taken from the stored copy) and
/// <see cref="ConflictException"/> thrown.
/// </summary>
public sealed class InMemoryAssistantRunRepository : IAssistantRunRepository
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, AssistantRun> _runs = [];
    private readonly Dictionary<Guid, (AssistantRunStatus Status, string? Error, DateTime? CompletedAt)> _stored = [];

    /// <summary>Every run, as last saved.</summary>
    public IReadOnlyList<AssistantRun> Runs
    {
        get
        {
            lock (_gate)
                return _runs.Values.ToList();
        }
    }

    public Task<AssistantRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => ReadAsync(id, cancellationToken);

    public Task<AssistantRun?> ReadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_runs.GetValueOrDefault(id));
    }

    public Task AddAsync(AssistantRun run, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _runs[run.Id] = run;
            _stored[run.Id] = (run.Status, run.Error, run.CompletedAt);
        }
        return Task.CompletedTask;
    }

    public Task<int> CountStartedSinceAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_runs.Values.Count(r => r.UserId == userId && r.CreatedAt >= since));
    }

    public Task<AssistantRun?> FindRunningAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_runs.Values
                .Where(r => r.UserId == userId && r.CreatedAt >= since && _stored[r.Id].Status == AssistantRunStatus.Running)
                .MaxBy(r => r.CreatedAt));
    }

    public Task<IReadOnlyList<AssistantRun>> ListRecentAsync(
        Guid userId, Guid workspaceId, AssistantMode mode, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AssistantRun>>(_runs.Values
                .Where(r => r.UserId == userId && r.WorkspaceId == workspaceId && r.Mode == mode)
                .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Take(limit).ToList());
    }

    public Task<int> FailStaleAsync(DateTime startedBefore, string message, DateTime now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var stale = _runs.Values.Where(r => _stored[r.Id].Status == AssistantRunStatus.Running && r.CreatedAt < startedBefore).ToList();
            foreach (var run in stale)
                _stored[run.Id] = (AssistantRunStatus.Failed, message, now);
            return Task.FromResult(stale.Count);
        }
    }

    public Task<int> PruneAsync(DateTime createdBefore, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var old = _runs.Values.Where(r => r.CreatedAt < createdBefore).Select(r => r.Id).ToList();
            foreach (var id in old)
            {
                _runs.Remove(id);
                _stored.Remove(id);
            }
            return Task.FromResult(old.Count);
        }
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            foreach (var run in _runs.Values)
            {
                var stored = _stored[run.Id];
                if (stored.Status != AssistantRunStatus.Running && stored.Status != run.Status)
                {
                    // Finished elsewhere: "reload" what was stored.
                    Reload(run, stored);
                    throw new ConflictException("The assistant request changed meanwhile.");
                }
                _stored[run.Id] = (run.Status, run.Error, run.CompletedAt);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Marks a run as another process would have stored it (a cancel, a stale clean-up).</summary>
    public void StoreElsewhere(Guid id, AssistantRunStatus status, string? error = null)
    {
        lock (_gate)
            _stored[id] = (status, error, DateTime.UtcNow);
    }

    public AssistantRunStatus StoredStatus(Guid id)
    {
        lock (_gate)
            return _stored[id].Status;
    }

    private static void Reload(AssistantRun run, (AssistantRunStatus Status, string? Error, DateTime? CompletedAt) stored)
    {
        typeof(AssistantRun).GetProperty(nameof(AssistantRun.Status))!.SetValue(run, stored.Status);
        typeof(AssistantRun).GetProperty(nameof(AssistantRun.Error))!.SetValue(run, stored.Error);
        typeof(AssistantRun).GetProperty(nameof(AssistantRun.CompletedAt))!.SetValue(run, stored.CompletedAt);
    }
}
