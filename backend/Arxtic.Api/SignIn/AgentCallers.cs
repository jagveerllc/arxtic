using System.Security.Claims;
using Arxtic.Application.Agents;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Tools;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.SignIn;

namespace Arxtic.Api.SignIn;

/// <summary>Who an API key or a connected assistant acts for, and what it may do there today.</summary>
internal sealed class AgentCallers(IUserRepository users, IWorkspaceRepository workspaces, TimeProvider clock)
{
    /// <exception cref="RuleException">403: its person left the workspace.</exception>
    /// <exception cref="FeatureNotIncludedException">402: the plan has no agents.</exception>
    public async Task<ToolCaller> FindAsync(ClaimsPrincipal agent, CancellationToken ct)
    {
        var user = await users.GetBySubAsync(agent.RequireSubject(), ct);
        var (workspace, role) = (user is null ? null : (await workspaces.ListForUserAsync(user.Id, ct))
                .SingleOrDefault(m => m.Workspace.ExternalId == agent.AgentWorkspaceId()))
            ?? throw new RuleException(403, "Its owner isn't a member of the workspace any more.");
        var plan = workspace.PlanAt(clock);
        plan.RequireIncluded();
        plan.Require(EntitlementKeys.Features.Agents);

        return new ToolCaller(user!.Sub, user.Id, user.DisplayName, workspace.Id, workspace.Slug,
            AgentScopes.Effective(AgentScopes.Of(agent), role), ToolClient.Mcp, AgentNames.AuthorName(agent.AgentName(), user),
            agent.IsKey() ? Guid.Parse(agent.AgentId()!) : null, AgentNames.AgentName(agent.AgentName()), IsConnector: true);
    }
}
