using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Downloads;
using Jagveer.Platform.Runtime.Workspaces;

namespace Arxtic.Application.Entitlements;

/// <summary>
/// Arxtic's entitlement keys: the contract the control plane's catalog fills for <c>products.arxtic</c>.
/// docs/workspaces.md documents each one. Keys are lowercase; unknown keys in a claim are ignored.
/// </summary>
public static class EntitlementKeys
{
    public static class Features
    {
        /// <summary>AI generation, such as live section runs.</summary>
        public const string Ai = "ai";

        /// <summary>Publishing a document as a public page, and serving it (checked on every request, CONTRACTS C21).</summary>
        public const string PublicPages = "public_pages";

        /// <summary>Agent tokens and the MCP server (CONTRACTS C27): checked on every <c>/mcp</c> request.</summary>
        public const string Agents = "agents";

        /// <summary>
        /// Source hooks (CONTRACTS C34): creating one, and every request one receives. Only when the server has
        /// <c>Sources:Hooks:Enabled</c>.
        /// </summary>
        public const string SourceHooks = "source_hooks";

        /// <summary>Every feature Arxtic knows.</summary>
        public static readonly IReadOnlyList<string> All = [Ai, PublicPages, Agents, SourceHooks];
    }

    public static class Limits
    {
        /// <summary>Non-archived projects per workspace. Creating or unarchiving past it is refused.</summary>
        public const string Projects = "projects";

        /// <summary>Members per team. Accounts enforces seats.</summary>
        public const string Members = "members";

        /// <summary>
        /// The shortest source check interval, in minutes (rounded up to an interval). Not a count: setting a
        /// shorter interval is refused, and sources that already have one are checked at this floor instead.
        /// </summary>
        public const string MinCheckInterval = "min_check_interval";

        /// <summary>
        /// Live sections per workspace, detached ones not counted. Creating one past it is refused; a detached
        /// section that comes back (undo) is never refused.
        /// </summary>
        public const string LiveSections = "live_sections";

        /// <summary>
        /// Guests per workspace: people with a share on one of its documents who aren't members (CONTRACTS C16.6).
        /// A new share or a link redemption that would add one past it is refused. Guests never take seats.
        /// </summary>
        public const string Guests = "guests";

        /// <summary>
        /// Megabytes (MiB) of files per workspace: uploads and the images of imported Word files, those of documents in
        /// the trash included. An upload that would pass it is refused; an import past it keeps its text, not its images.
        /// </summary>
        public const string StorageMb = "storage_mb";

        /// <summary>
        /// Megabytes (MiB) of the workspace's files that may be downloaded in a calendar month, UTC. Guests and visitors stop at it,
        /// members at twice as much (<see cref="DownloadMeter"/>).
        /// </summary>
        public const string MonthlyDeliveryMb = DownloadMeter.PlanLimit;

        public static readonly IReadOnlyList<string> All = [Projects, Members, MinCheckInterval, LiveSections, Guests, StorageMb, MonthlyDeliveryMb];
    }
}

/// <summary>What a workspace's plan allows today, and the sentences that say what it doesn't.</summary>
public static class WorkspacePlans
{
    public static WorkspaceEntitlements PlanAt(this Workspace workspace, TimeProvider clock) =>
        WorkspaceEntitlements.Read(workspace.Plan, clock.GetUtcNow());

    /// <summary>402 <c>feature-not-included</c> unless the plan has the feature.</summary>
    public static void Require(this WorkspaceEntitlements plan, string feature) =>
        plan.RequireFeature(feature, feature switch
        {
            EntitlementKeys.Features.Ai => "AI generation isn't included in this workspace's plan.",
            EntitlementKeys.Features.PublicPages => "Public pages aren't included in this workspace's plan.",
            EntitlementKeys.Features.Agents => "API keys and agents aren't included in this workspace's plan.",
            EntitlementKeys.Features.SourceHooks => "Source hooks aren't included in this workspace's plan.",
            _ => null
        });

    /// <summary>402 <c>limit-reached</c> when the workspace already has <paramref name="count"/>, and that is all it may have.</summary>
    public static void RequireRoom(this WorkspaceEntitlements plan, string limit, int count)
    {
        var max = plan.Limit(limit);
        plan.RequireBelowLimit(limit, count, limit switch
        {
            EntitlementKeys.Limits.Projects => $"This workspace has reached its limit of {max} active projects. Archive a project or upgrade.",
            EntitlementKeys.Limits.LiveSections => $"This workspace has reached its limit of {max} live sections. Remove a live section or upgrade.",
            EntitlementKeys.Limits.Guests => $"This workspace has reached its limit of {max} guests. Remove a guest's access or upgrade.",
            _ => null
        });
    }
}
