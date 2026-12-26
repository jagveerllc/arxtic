using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Workspaces;

public sealed class WorkspaceActivityRepository(WorkspacesDbContext db) : IWorkspaceActivityRepository
{
    private static readonly ListOrder<WorkspaceActivity> Newest = ListOrder<WorkspaceActivity>.ByDescending(a => a.Id);

    /// <summary>
    /// An INSERT of its own, past the change tracker: the context is the scope's, shared with the handler that made the
    /// change, and recording must neither save what the handler left pending nor leave a failed entry behind for its
    /// next save.
    /// </summary>
    public async Task AddAsync(WorkspaceActivity entry, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO workspace_activity
                 (workspace_id, occurred_at, action, actor_user_id, person_user_id, target_kind, target_id, target_label,
                  subject, from_value, to_value)
             VALUES
                 ({entry.WorkspaceId}, {entry.OccurredAt}, {entry.Action}, {entry.ActorUserId}, {entry.PersonUserId},
                  {entry.TargetKind}, {entry.TargetId}, {entry.TargetLabel}, {entry.Subject}, {entry.From}, {entry.To})
             """,
            cancellationToken);

    public Task<ListPage<WorkspaceActivity>> ListAsync(
        Guid workspaceId, IReadOnlyCollection<string>? actions, string? cursor, int? limit, CancellationToken cancellationToken = default)
    {
        var entries = db.WorkspaceActivities.AsNoTracking().Where(a => a.WorkspaceId == workspaceId);
        if (actions is { Count: > 0 })
            entries = entries.Where(a => actions.Contains(a.Action));
        return Newest.PageAsync(entries, cursor, limit, cancellationToken);
    }

    public Task<int> PruneAsync(DateTime olderThan, int batchSize, CancellationToken cancellationToken = default) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             DELETE FROM workspace_activity WHERE id IN (
                 SELECT id FROM workspace_activity WHERE occurred_at < {olderThan} ORDER BY occurred_at LIMIT {batchSize})
             """,
            cancellationToken);
}
