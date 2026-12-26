using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Keys;

namespace Arxtic.Application.Agents;

/// <summary>
/// Who has API keys in a workspace, and what they may do (C27.2). Any member makes keys, when the plan has agents. Owners
/// and Admins see and revoke everyone's.
/// </summary>
public sealed class ApiKeyRules(
    IUserRepository users, IWorkspaceRepository workspaces, IAccessControlService access, IWorkspaceActivityLog activity, TimeProvider clock) : IApiKeyRules
{
    public async Task<KeyPermit?> FindAsync(string sub, string workspace, bool making, CancellationToken ct)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, sub, workspace, WorkspacePermission.Read, ct);
        if (making)
        {
            var plan = caller.Workspace.PlanAt(clock);
            plan.RequireIncluded();
            plan.Require(EntitlementKeys.Features.Agents);
        }
        return new(caller.Workspace.ExternalId, AgentScopes.Names(AgentScopes.AllowedFor(caller.Role)), WorkspacePermissions.CanManageMembers(caller.Role));
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadNamesAsync(IReadOnlyCollection<string> subs, CancellationToken ct) =>
        (await users.ListBySubsAsync(subs, ct)).ToDictionary(user => user.Sub, user => user.DisplayName);

    public async Task LogAsync(ApiKey key, bool revoked, string by, CancellationToken ct)
    {
        var people = (await users.ListBySubsAsync([by, key.Subject], ct)).ToDictionary(user => user.Sub, user => user.Id);
        var workspace = (await workspaces.ListForUserAsync(people[by], ct)).Single(m => m.Workspace.ExternalId == key.WorkspaceId).Workspace;
        await activity.RecordAsync(new ActivityEntry(workspace.Id, revoked ? WorkspaceActions.AgentTokenRevoked : WorkspaceActions.AgentTokenCreated, people[by])
        {
            PersonUserId = key.Subject != by && people.TryGetValue(key.Subject, out var owner) ? owner : null,
            Target = ActivityTarget.Of(key),
            To = revoked ? null : string.Join(' ', key.Scopes)
        }, ct);
    }
}
