using Arxtic.Application.Entitlements;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Sources.Hooks;

/// <summary>
/// Whether a hook may ask for a check of a source (C34.4 step 3, and every app hook's match): its workspace isn't
/// deleted, includes Arxtic, and its plan has <c>source_hooks</c>.
/// </summary>
public sealed class HookWorkspaceGate(IProjectRepository projects, IWorkspaceRepository workspaces, TimeProvider clock)
{
    public async Task<bool> AllowsAsync(Source source, CancellationToken ct)
    {
        var project = await projects.GetByIdAsync(source.ProjectId, ct);
        var workspace = project is null ? null : await workspaces.GetByIdAsync(project.WorkspaceId, ct);
        return workspace is { IsDeleted: false } && workspace.PlanAt(clock).HasFeature(EntitlementKeys.Features.SourceHooks);
    }
}
