using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// The workspace's <c>storage_mb</c> limit (<see cref="EntitlementKeys.Limits.StorageMb"/>): what its files, and the notes and
/// documents kept as sources, take, and whether more fit. Checked before the bytes are stored; uploads at the same moment can each pass the check, so the
/// limit can be passed by the files in flight.
/// </summary>
public sealed class WorkspaceStorage(
    TimeProvider clock, IDocumentFileRepository files, IProjectRepository projects, ISourceRepository sources)
{
    public const long BytesPerMb = 1024L * 1024;

    /// <summary>The bytes the workspace holds. An archived project's documents count too.</summary>
    public async Task<long> UsedAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var projectIds = (await projects.ListByWorkspaceAsync(workspaceId, cancellationToken)).Select(p => p.Id).ToList();
        return await files.TotalBytesAsync(workspaceId, cancellationToken) + await sources.TextBytesAsync(projectIds, cancellationToken);
    }

    /// <summary>Whether <paramref name="bytes"/> more fit within the workspace's limit (always, without one).</summary>
    public async Task<bool> FitsAsync(Workspace workspace, long bytes, CancellationToken cancellationToken)
    {
        if (workspace.PlanAt(clock).Limit(EntitlementKeys.Limits.StorageMb) is not { } max)
            return true;
        return await UsedAsync(workspace.Id, cancellationToken) + bytes <= max * BytesPerMb;
    }

    /// <summary>402 <c>limit-reached</c> (<c>limit: storage_mb</c>) unless <paramref name="bytes"/> more fit.</summary>
    public async Task RequireRoomAsync(Workspace workspace, long bytes, CancellationToken cancellationToken)
    {
        if (await FitsAsync(workspace, bytes, cancellationToken))
            return;
        var max = workspace.PlanAt(clock).Limit(EntitlementKeys.Limits.StorageMb)!.Value;
        var size = max % 1024 == 0 && max > 0 ? $"{max / 1024} GB" : $"{max} MB";
        throw new LimitReachedException(EntitlementKeys.Limits.StorageMb, max,
            $"This doesn't fit in the workspace's {size} of file storage. To make room, delete notes and uploaded documents from a project's sources, move documents with images or files to the trash and delete them there for good, or upgrade.");
    }
}
