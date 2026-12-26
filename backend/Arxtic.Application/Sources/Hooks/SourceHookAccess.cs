using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// The checks every member hook route makes (CONTRACTS C34.2), in this order: hooks are on (else 404), the caller may
/// edit content in the source's project (else 403, or 404 for another workspace's), and the workspace's plan has
/// <c>source_hooks</c> (else 402 <c>feature-not-included</c>).
/// </summary>
public sealed class SourceHookAccess(
    IUserRepository users,
    IAccessControlService access,
    ISourceRepository sources,
    TimeProvider clock,
    IOptions<SourceHooksOptions> options)
{
    public async Task<(User User, Source Source)> RequireAsync(string requesterSub, Guid projectId, Guid sourceId, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            throw new RuleException(404, "Source hooks are off on this server.");

        var (user, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, requesterSub, projectId, WorkspacePermission.EditContent, ct);
        var source = await sources.GetByIdAsync(sourceId, ct);
        if (source is null || source.ProjectId != projectId)
            throw new RuleException(404, "Source not found.");

        membership.Workspace.PlanAt(clock).Require(EntitlementKeys.Features.SourceHooks);
        return (user, source);
    }
}

/// <summary>422 <c>hook-mode-not-allowed</c>: the source's connector doesn't take hooks in that mode (C34.2).</summary>
public sealed class HookModeNotAllowedException(HookMode mode, ConnectorType connector)
    : ProblemException("hook-mode-not-allowed", 422, "Hook mode not allowed",
        connector.HoldsItsContent()
            ? $"A {connector} source has no hooks: it doesn't change outside Arxtic, or has its own route."
            : $"A {connector} source can't have a hook in {mode} mode. Token mode works for every source that can change.")
{
    public HookMode Mode { get; } = mode;
}

/// <summary>
/// Which hook modes a source may use: none for a source that only changes inside Arxtic, or has its own route (a
/// note, an upload, inbound mail); else Token, and another mode only when this server verifies it and the connector's
/// catalog entry lists it (C31.2's <c>HookModes</c>).
/// </summary>
public static class HookModePolicy
{
    public static bool Allows(IConnectorFactory connectors, ConnectorType connector, HookMode mode, HookVerifiers verifiers)
    {
        if (connector.HoldsItsContent())
            return false;
        if (mode == HookMode.Token)
            return true;
        if (verifiers.For(mode) is null || !connectors.Supports(connector))
            return false;
        try
        {
            return connectors.GetConnector(connector).Describe().HookModes.Contains(mode);
        }
        catch (NotSupportedException)
        {
            // A connector without a catalog entry takes Token hooks only.
            return false;
        }
    }
}
