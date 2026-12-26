using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;

namespace Arxtic.Application.Documents.Files;

/// <summary>Copy a member's readable attachments for duplicates and workspace templates.</summary>
public sealed class DocumentFileCopies(
    IDocumentFileRepository files, DocumentShareGrants shares, WorkspaceStorage storage, FileStore store)
{
    public async Task<IReadOnlyList<DocumentFileInfo>> PlanAsync(
        WorkspaceCaller caller, IReadOnlyCollection<Guid> references, CancellationToken ct)
    {
        if (references.Count == 0)
            return [];
        var hidden = (await shares.HiddenFromAsync(caller, ct)).ToHashSet();
        var attachments = (await files.ListInfoAsync(references, ct))
            .Where(f => f.DocumentId is not null && DocumentFileRules.Readable(f, caller.Workspace.Id, hidden))
            .ToList();
        if (attachments.Count > 0)
            await storage.RequireRoomAsync(caller.Workspace, attachments.Sum(f => f.SizeBytes), ct);
        return attachments;
    }

    public async Task<DocumentFile?> CopyAsync(WorkspaceCaller caller, DocumentFileInfo info, Guid? destination, CancellationToken ct)
    {
        if (await files.GetByIdAsync(info.Id, ct) is not { } file || DocumentFileInfo.Of(file) != info)
            return null;
        await using var source = await store.OpenReadAsync(file, ct);
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct);
        var copy = new DocumentFile(caller.Workspace.Id, destination, file.Name, file.ContentType, buffer.Length, caller.User.Id);
        await store.StoreAsync(copy, buffer.ToArray(), ct);
        try
        {
            await files.AddAsync(copy, ct);
            await files.SaveChangesAsync(ct);
            return copy;
        }
        catch
        {
            if (copy.StorageKey is { } key)
                await store.DeleteObjectsAsync([key], CancellationToken.None);
            throw;
        }
    }
}
