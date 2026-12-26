using Arxtic.Application.Archives;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Workspaces;

/// <summary>
/// Erases what workspaces deleted in Accounts hold (a deleted account's Personal workspace, a deleted Team), over
/// the one database the contexts share. Nothing new starts on them first and nothing still running writes into them
/// after: queued jobs of their sources, snapshots and archives are canceled, and while one still runs (a source check,
/// an embedding, an export or an import) the erasure waits (<see cref="ErasureWaitingException"/>) before touching
/// anything else. Then their archives (with their zips), the objects of their files, their documents for good
/// (<see cref="DocumentPurge"/>: the collab service's copy, live sections; versions, links, shares, reviews and
/// projections cascade), comments, notifications, project channels, assistant conversations, agent tokens, embeds,
/// embeddings, templates, groups for sharing, what was downloaded, the activity log, workspace files, sources (with their snapshots, hooks
/// and inbound mail), the accounts their projects are connected to and projects with their
/// review settings. An object that can't be deleted throws before its row goes. Memberships and the workspace row are
/// the caller's. Every step is idempotent, so a later call finishes.
/// </summary>
public sealed class WorkspaceContentEraser(
    WorkspacesDbContext db,
    IDocumentRepository documents,
    DocumentPurge purge,
    IArchiveRepository archives,
    ArchiveStore archiveStore,
    FileStore fileStore,
    IOutsideAccounts accounts)
{
    /// <summary>What was erased: documents and projects.</summary>
    public sealed record Erased(int Documents, int Projects);

    public async Task<Erased> EraseAsync(Guid[] workspaceIds, CancellationToken cancellationToken)
    {
        if (workspaceIds.Length == 0)
            return new Erased(0, 0);

        var projectIds = await Ids($"SELECT \"Id\" AS \"Value\" FROM \"Projects\" WHERE \"WorkspaceId\" = ANY({workspaceIds})", cancellationToken);
        var sourceIds = await Ids($"SELECT \"Id\" AS \"Value\" FROM \"Sources\" WHERE \"ProjectId\" = ANY({projectIds})", cancellationToken);
        var snapshotIds = await Ids($"SELECT id AS \"Value\" FROM source_snapshots WHERE source_id = ANY({sourceIds})", cancellationToken);
        var sectionIds = await Ids($"SELECT id AS \"Value\" FROM live_sections WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await StopJobsAsync([.. sourceIds, .. snapshotIds, .. sectionIds], "a source check, embedding or live section", cancellationToken);
        await EraseArchivesAsync(Guid.Empty, workspaceIds, cancellationToken);

        // The objects of their files (their documents' and their own, such as a template's images) before any row: one
        // that can't be deleted stops the erasure with the rows still there to find.
        var storedFiles = await db.Database
            .SqlQuery<string>($"SELECT storage_key AS \"Value\" FROM document_files WHERE workspace_id = ANY({workspaceIds}) AND storage_key IS NOT NULL")
            .ToListAsync(cancellationToken);
        await fileStore.EraseObjectsAsync(storedFiles, cancellationToken, wholeWorkspace: true);

        var documentIds = await Ids($"SELECT id AS \"Value\" FROM documents WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        foreach (var documentId in documentIds)
        {
            if (await documents.GetByIdAsync(documentId, cancellationToken) is { } document)
                await purge.DeleteAsync(document, cancellationToken, workspaceFilesHandled: true);
        }

        await Sql($"DELETE FROM comment_threads WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM notifications WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM \"Channels\" WHERE \"OwnerId\" = ANY({projectIds})", cancellationToken);
        await Sql($"DELETE FROM project_review_settings WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM assistant_runs WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM section_embeds WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM snapshot_embeddings WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM source_chunks WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM workspace_templates WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        // Groups for sharing: their members and the documents shared with them go with them (ON DELETE CASCADE).
        await Sql($"DELETE FROM share_groups WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM model_call_counts WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"""
            DELETE FROM "DownloadUsage" WHERE "WorkspaceId" IN (SELECT "ExternalId" FROM "Workspaces" WHERE "Id" = ANY({workspaceIds}))
            """, cancellationToken);
        await Sql($"DELETE FROM workspace_activity WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        // Files no document holds (a template's images, uploads to the workspace); their objects went above.
        await Sql($"DELETE FROM document_files WHERE workspace_id = ANY({workspaceIds})", cancellationToken);
        await Sql($"DELETE FROM \"Sources\" WHERE \"Id\" = ANY({sourceIds})", cancellationToken);
        await EraseAccountsAsync(
            await Ids($"SELECT \"Id\" AS \"Value\" FROM \"OutsideAccounts\" WHERE \"OwnerId\" = ANY({projectIds})", cancellationToken),
            cancellationToken);
        await Sql($"DELETE FROM \"Projects\" WHERE \"Id\" = ANY({projectIds})", cancellationToken);
        return new Erased(documentIds.Length, projectIds.Length);
    }

    /// <summary>
    /// Erases the archives <paramref name="requestedBy"/> asked for (<see cref="Guid.Empty"/>: nobody) and those of
    /// <paramref name="workspaceIds"/>, with their zips and jobs. Queued jobs are canceled first, so none starts; while
    /// one still runs nothing is erased (<see cref="ErasureWaitingException"/>): an export would store its zip after,
    /// an import write documents and sources.
    /// </summary>
    public async Task EraseArchivesAsync(Guid requestedBy, Guid[] workspaceIds, CancellationToken cancellationToken)
    {
        var found = await archives.ListForErasureAsync(requestedBy, workspaceIds, cancellationToken);
        if (found.Count == 0)
            return;
        await StopJobsAsync(found.Select(a => a.Id).ToArray(), "an export or an import", cancellationToken);
        foreach (var archive in found)
        {
            await archiveStore.EraseAsync(archive, cancellationToken);
            archives.Remove(archive);
        }
        await archives.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Forgets accounts at other services. What a sign-in gave goes back to the service (C33.6, best effort).</summary>
    public async Task EraseAccountsAsync(Guid[] accountIds, CancellationToken cancellationToken)
    {
        foreach (var id in accountIds)
            await accounts.RemoveAsync(id, cancellationToken);
    }

    /// <summary>
    /// Deletes the jobs of <paramref name="targetIds"/> that aren't running (queued ones never start: a claim checks the
    /// status it read), then waits for any that is.
    /// </summary>
    private async Task StopJobsAsync(Guid[] targetIds, string what, CancellationToken cancellationToken)
    {
        if (targetIds.Length == 0)
            return;
        await Sql($"DELETE FROM \"UpdateJobs\" WHERE \"TargetId\" = ANY({targetIds}) AND \"Status\" <> 'Running'", cancellationToken);
        var running = await db.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM \"UpdateJobs\" WHERE \"TargetId\" = ANY({targetIds}) AND \"Status\" = 'Running'")
            .SingleAsync(cancellationToken);
        if (running > 0)
            throw new ErasureWaitingException(what);
    }

    private async Task<Guid[]> Ids(FormattableString sql, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>(sql).ToListAsync(cancellationToken)).ToArray();

    private Task<int> Sql(FormattableString sql, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(sql, cancellationToken);
}
