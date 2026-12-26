namespace Arxtic.Domain.Projects;

public interface IProjectRepository
{
    Task<Project?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Project>> ListByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>Counts toward the <c>projects</c> limit: archived projects don't.</summary>
    Task<int> CountNonArchivedByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task AddAsync(Project project, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="action"/> in a transaction that holds a lock on the workspace's projects, so a
    /// count-then-insert check (the <c>projects</c> limit) can't be passed by concurrent requests. The action may
    /// run again if the database connection fails transiently, so it must be safe to repeat.
    /// </summary>
    Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default);
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
