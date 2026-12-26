using System.Security.Claims;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.SignIn;
using Jagveer.Platform.Runtime.Workspaces;

namespace Arxtic.Api.SignIn;

/// <summary>Lets in an assistant that someone connected in Accounts, when Arxtic knows them and the workspace (C27.3).</summary>
internal sealed class ConnectionCheck(IUserRepository users, IWorkspaceRepository workspaces, TimeProvider clock) : IConnectionAdmission
{
    public async Task<IEnumerable<Claim>?> AdmitAsync(Connection connection, ClaimedWorkspace workspace, CancellationToken ct)
    {
        var membership = await users.GetBySubAsync(connection.AccountSub, ct) is { } user
            ? (await workspaces.ListForUserAsync(user.Id, ct)).SingleOrDefault(m => m.Workspace.ExternalId == workspace.Id)
            : null;
        if (membership is null)
            return null;
        workspace.Require("Arxtic", membership.Role.ToString(), membership.Workspace.Revision, membership.Workspace.PlanAt(clock));
        return [];
    }
}
