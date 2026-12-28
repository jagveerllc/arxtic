using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Downloads;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// Opens a file to send it to someone, and counts it toward what the workspace's plan lets be downloaded in a month
/// (<see cref="EntitlementKeys.Limits.MonthlyDeliveryMb"/>, CONTRACTS C22). Call it once access is decided. Member exports and
/// copies read files through <see cref="FileStore"/>, uncounted.
/// </summary>
public sealed class FileDownloads(FileStore store, IWorkspaceRepository workspaces, DownloadMeter downloads, TimeProvider clock)
{
    /// <param name="member">Whether the person is in the file's workspace: false for a guest, a visitor and who only has a link.</param>
    /// <exception cref="ProblemException">429: the month's downloads are used up, or this visitor's share of what has no limit.</exception>
    public async Task<FileDownload> OpenAsync(DocumentFile file, bool member, CancellationToken cancellationToken)
    {
        var workspace = await workspaces.GetByIdAsync(file.WorkspaceId, cancellationToken) ?? throw new RuleException(404, "File not found.");
        await downloads.CountAsync(workspace.ExternalId, DownloadMeter.LimitOf(workspace.PlanAt(clock)), member, file.SizeBytes, cancellationToken);
        var content = await store.OpenReadAsync(file, cancellationToken);
        return new FileDownload(content, file.ContentType, file.Name, file.SizeBytes, file.IsImage);
    }
}
