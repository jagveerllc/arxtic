using Jagveer.Platform.Contracts;

namespace Arxtic.Domain.Workspaces;

/// <summary>The <c>workspace_activity</c> table (CONTRACTS C50).</summary>
public interface IWorkspaceActivityRepository
{
    /// <summary>Saves one entry at once, on its own: nothing else the caller has pending is saved with it.</summary>
    Task AddAsync(WorkspaceActivity entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// A page of the workspace's entries, newest first, and only <paramref name="actions"/> when given.
    /// </summary>
    Task<ListPage<WorkspaceActivity>> ListAsync(
        Guid workspaceId, IReadOnlyCollection<string>? actions, string? cursor, int? limit, CancellationToken cancellationToken = default);

    /// <summary>Deletes at most <paramref name="batchSize"/> entries from before <paramref name="olderThan"/>; returns how many.</summary>
    Task<int> PruneAsync(DateTime olderThan, int batchSize, CancellationToken cancellationToken = default);
}
