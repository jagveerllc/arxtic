using Arxtic.Application.Entitlements;
using Arxtic.Application.Usage;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Pipeline.Services;

/// <summary>The workspace a generation runs in and who it is attributed to.</summary>
public sealed record GenerationScope(Workspace Workspace, User AttributedTo);

/// <summary>
/// The generation can't run but nothing is wrong with the job: the pipeline marks the run skipped (not failed), so
/// scheduled runs don't fail over and over.
/// </summary>
public sealed class GenerationSkippedException(string reason) : Exception(reason);

/// <summary>
/// The checks before AI works in the background, such as a live section run. The workspace must include Arxtic and have
/// the <c>ai</c> feature, and somebody must be charged (<see cref="UsageAttribution"/>): the person who asked while they
/// may still edit content, else an Owner. With nobody the run is skipped (<see cref="GenerationSkippedException"/>).
/// </summary>
public sealed class AiGenerationGate(
    IWorkspaceRepository workspaces, IUserRepository users, IUsageMeter usage, TimeProvider clock, ILogger<AiGenerationGate> logger)
{
    /// <summary>
    /// Checks that a generation may run in <paramref name="workspaceId"/> and resolves who it is charged to.
    /// <paramref name="target"/> (for example <c>section 3f2…</c>) only labels log lines.
    /// </summary>
    public async Task<GenerationScope> AuthorizeAsync(
        Guid workspaceId, string target, Guid? triggeredByUserId, CancellationToken cancellationToken)
    {
        var workspace = await workspaces.GetByIdAsync(workspaceId, cancellationToken);
        if (workspace is null || workspace.IsDeleted)
            throw new RuleException(404, "This workspace doesn't exist anymore.");

        var plan = workspace.PlanAt(clock);
        plan.RequireIncluded();
        plan.Require(EntitlementKeys.Features.Ai);

        var attributedTo = await UsageAttribution.ResolveAsync(workspaces, users, workspace, triggeredByUserId, cancellationToken);
        if (attributedTo is null)
        {
            logger.LogWarning(
                "Skipping generation for {Target}: workspace {WorkspaceId} has no member who can be charged for it",
                target, workspace.Id);
            throw new GenerationSkippedException($"Workspace {workspace.Id} has no member the usage can be attributed to");
        }

        return new GenerationScope(workspace, attributedTo);
    }

    /// <summary>Holds what a run of a section is expected to take.</summary>
    public Task<UsageHold> ReserveAsync(GenerationScope scope, Guid runId, long tokens, CancellationToken cancellationToken) =>
        usage.ReserveTokensAsync(scope.Workspace, scope.AttributedTo.Sub, tokens, $"generation-run:{runId}", cancellationToken);
}
