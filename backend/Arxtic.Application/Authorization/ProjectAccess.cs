using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Authorization;

/// <summary>
/// Shared project authorization used by project and source handlers. A project the caller can't see,
/// and project/entity mismatches, surface as not found so callers cannot tell "no such id" from "not yours". A
/// member whose role doesn't allow the action (a Viewer editing) gets 403.
/// </summary>
public static class ProjectAccess
{
    public static async Task<User> RequireAsync(
        IUserRepository users,
        IAccessControlService access,
        string? requesterSub,
        Guid projectId,
        CancellationToken cancellationToken,
        WorkspacePermission permission = WorkspacePermission.Read) =>
        (await RequireMembershipAsync(users, access, requesterSub, projectId, permission, cancellationToken)).User;

    /// <summary>The caller, the project, its workspace and the caller's role, after checking <paramref name="permission"/>.</summary>
    public static async Task<(User User, ProjectMembership Access)> RequireMembershipAsync(
        IUserRepository users,
        IAccessControlService access,
        string? requesterSub,
        Guid projectId,
        WorkspacePermission permission,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            throw new RuleException(403, "Authentication is required.");

        var user = await users.RequireAsync(requesterSub, cancellationToken);

        var membership = await access.GetProjectAccessAsync(user.Id, projectId, cancellationToken)
                         ?? throw new RuleException(404, "Project not found.");

        if (!membership.Role.Allows(permission))
            throw new RuleException(403, permission == WorkspacePermission.EditContent
                ? "Viewers can't change content in this workspace."
                : "Your role in this workspace doesn't allow this.");

        return (user, membership);
    }

    public static async Task<Source> RequireSourceAsync(
        IUserRepository users,
        IAccessControlService access,
        ISourceRepository sources,
        string? requesterSub,
        Guid projectId,
        Guid sourceId,
        CancellationToken cancellationToken,
        WorkspacePermission permission = WorkspacePermission.Read)
    {
        await RequireAsync(users, access, requesterSub, projectId, cancellationToken, permission);
        return await SourceOfAsync(sources, projectId, sourceId, cancellationToken);
    }

    /// <summary>A source of a project the caller was found to have access to.</summary>
    public static async Task<Source> SourceOfAsync(ISourceRepository sources, Guid projectId, Guid sourceId, CancellationToken cancellationToken)
    {
        var source = await sources.GetByIdAsync(sourceId, cancellationToken)
                     ?? throw new RuleException(404, "Source not found.");

        if (source.ProjectId != projectId)
            throw new RuleException(404, "Source not found.");

        return source;
    }
}
