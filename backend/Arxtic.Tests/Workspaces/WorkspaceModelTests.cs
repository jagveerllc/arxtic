using Arxtic.Domain.Workspaces;
using Arxtic.Tests.TestSupport;
using Xunit;

namespace Arxtic.Tests.Workspaces;

public sealed class WorkspaceModelTests
{
    [Theory]
    [InlineData(WorkspaceRole.Viewer, false, false)]
    [InlineData(WorkspaceRole.Member, true, false)]
    [InlineData(WorkspaceRole.Admin, true, true)]
    [InlineData(WorkspaceRole.Owner, true, true)]
    public void Permissions_FollowTheRoleTable(WorkspaceRole role, bool edit, bool manage)
    {
        Assert.True(WorkspacePermissions.CanRead(role));
        Assert.Equal(edit, WorkspacePermissions.CanEditContent(role));
        Assert.Equal(manage, WorkspacePermissions.CanManageSettings(role));
    }

    [Fact]
    public void AnOlderRevision_ChangesNothing()
    {
        var workspace = new Workspace("ws_1", WorkspaceKind.Team, "Acme", "acme", TestWorkspaces.NoFeatures, revision: 5);

        workspace.Update("Old", "old", TestWorkspaces.Everything, revision: 4);
        Assert.Equal(("Acme", "acme", TestWorkspaces.NoFeatures, 5), (workspace.Name, workspace.Slug, workspace.Plan, workspace.Revision));

        workspace.Update("Acme Inc", "acme-inc", TestWorkspaces.Everything, revision: 6);
        Assert.Equal(("Acme Inc", "acme-inc", TestWorkspaces.Everything, 6), (workspace.Name, workspace.Slug, workspace.Plan, workspace.Revision));
    }

    [Fact]
    public void ASlugGivenAway_ComesBackWithTheSameRevision()
    {
        var workspace = new Workspace("ws_1", WorkspaceKind.Team, "Acme", new string('a', Workspace.MaxSlugLength), plan: null, revision: 5);

        workspace.GiveSlugAway();
        Assert.Matches("^a+-[0-9a-f]{8}$", workspace.Slug);
        Assert.Equal(Workspace.MaxSlugLength, workspace.Slug.Length);

        workspace.Update("Acme", "acme", plan: null, revision: 5);
        Assert.Equal("acme", workspace.Slug);
    }

    [Fact]
    public void ADeletedTeam_NeverComesBack()
    {
        var at = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        var workspace = new Workspace("ws_1", WorkspaceKind.Team, "Acme", "acme", plan: null, revision: 3);

        workspace.MarkDeleted(at);
        workspace.MarkDeleted(at.AddMinutes(1));
        workspace.MarkErased(at.AddMinutes(2));
        workspace.MarkErased(at.AddMinutes(3));
        workspace.Update("Again", "again", TestWorkspaces.Everything, revision: 9);

        Assert.True(workspace.IsDeleted);
        Assert.Equal((at, at.AddMinutes(2), "acme"), (workspace.DeletedAtUtc, workspace.ErasedAtUtc, workspace.Slug));
    }
}
