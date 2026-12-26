using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Usage;

/// <summary>
/// Who metered usage in a workspace is attributed to (the control plane's <c>accountSub</c>): the member who
/// requested it while they may still edit content there, otherwise the workspace's longest-standing Owner. Null
/// when there is nobody (or they have no subject); the caller skips the action rather than fail on it.
/// </summary>
public static class UsageAttribution
{
    public static async Task<User?> ResolveAsync(
        IWorkspaceRepository workspaces,
        IUserRepository users,
        Workspace workspace,
        Guid? requestedByUserId,
        CancellationToken cancellationToken)
    {
        if (requestedByUserId is { } requesterId &&
            await workspaces.GetMemberAsync(workspace.Id, requesterId, cancellationToken) is { } requester &&
            WorkspacePermissions.CanEditContent(requester.Role) &&
            await users.GetByIdAsync(requesterId, cancellationToken) is { Sub.Length: > 0 } requestingUser)
        {
            return requestingUser;
        }

        var owners = (await workspaces.ListMembersAsync(workspace.Id, cancellationToken))
            .Where(m => m.Role == WorkspaceRole.Owner)
            .OrderBy(m => m.JoinedAtUtc);
        foreach (var owner in owners)
        {
            if (await users.GetByIdAsync(owner.UserId, cancellationToken) is { Sub.Length: > 0 } user)
                return user;
        }

        return null;
    }
}
