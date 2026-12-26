namespace Arxtic.Domain.Workspaces;

/// <summary>
/// What each <see cref="WorkspaceRole"/> may do. Every permission check in the app goes through here, so the role
/// table lives in one place:
/// <code>
///                         Viewer  Member  Admin  Owner
/// read content              x       x       x      x
/// create/edit/delete        .       x       x      x
/// groups, activity log      .       .       x      x
/// workspace settings        .       .       x      x
/// </code>
/// </summary>
public static class WorkspacePermissions
{
    public static bool CanRead(WorkspaceRole role) => true;

    public static bool CanEditContent(WorkspaceRole role) => role is WorkspaceRole.Owner or WorkspaceRole.Admin or WorkspaceRole.Member;

    public static bool CanManageMembers(WorkspaceRole role) => role is WorkspaceRole.Owner or WorkspaceRole.Admin;

    public static bool CanManageSettings(WorkspaceRole role) => role is WorkspaceRole.Owner or WorkspaceRole.Admin;
}

/// <summary>The actions <see cref="WorkspacePermissions"/> rules on, for callers that take one as a value.</summary>
public enum WorkspacePermission
{
    Read,
    EditContent,
    ManageMembers,
    ManageSettings
}

public static class WorkspacePermissionExtensions
{
    public static bool Allows(this WorkspaceRole role, WorkspacePermission permission) => permission switch
    {
        WorkspacePermission.Read => WorkspacePermissions.CanRead(role),
        WorkspacePermission.EditContent => WorkspacePermissions.CanEditContent(role),
        WorkspacePermission.ManageMembers => WorkspacePermissions.CanManageMembers(role),
        WorkspacePermission.ManageSettings => WorkspacePermissions.CanManageSettings(role),
        _ => false
    };
}
