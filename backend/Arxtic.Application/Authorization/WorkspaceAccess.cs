using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Authorization;

/// <summary>The caller and their membership of a workspace.</summary>
public sealed record WorkspaceCaller(User User, Workspace Workspace, WorkspaceRole Role);

/// <summary>
/// Shared workspace authorization for workspace-scoped handlers. A workspace the caller isn't a member of is not
/// found; a member whose role doesn't allow the action gets 403.
/// </summary>
public static class WorkspaceAccess
{
    public static async Task<WorkspaceCaller> RequireAsync(
        IUserRepository users,
        IAccessControlService access,
        string? requesterSub,
        string slug,
        WorkspacePermission permission,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            throw new RuleException(403, "Authentication is required.");

        var user = await users.RequireAsync(requesterSub, cancellationToken);

        var membership = await access.GetMembershipAsync(user.Id, slug, cancellationToken)
                         ?? throw new RuleException(404, "Workspace not found.");

        if (!membership.Role.Allows(permission))
            throw new RuleException(403, permission switch
            {
                WorkspacePermission.EditContent => "Viewers can't change content in this workspace.",
                WorkspacePermission.ManageMembers or WorkspacePermission.ManageSettings => "Only Owners and Admins can do this.",
                _ => "Only Owners can do this."
            });

        return new WorkspaceCaller(user, membership.Workspace, membership.Role);
    }
}
