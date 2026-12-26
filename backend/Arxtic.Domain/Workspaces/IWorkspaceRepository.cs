namespace Arxtic.Domain.Workspaces;

/// <summary>A workspace together with the caller's role in it.</summary>
public sealed record WorkspaceMembership(Workspace Workspace, WorkspaceRole Role);

public interface IWorkspaceRepository
{
    Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The workspace with this slug, unless it is deleted.</summary>
    Task<Workspace?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default);

    /// <summary>Every workspace the user belongs to, with their role, deleted ones left out.</summary>
    Task<IReadOnlyList<WorkspaceMembership>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<WorkspaceMember?> GetMemberAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>> ListDocumentGuestsAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkspaceMember>> ListMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default);
}
