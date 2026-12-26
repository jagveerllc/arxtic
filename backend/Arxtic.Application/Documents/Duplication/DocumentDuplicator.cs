using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Duplication;

/// <summary>
/// Makes a copy of a document in a project of its workspace (CONTRACTS C12, "Duplicate"). The copy holds the original's
/// accepted text (its reader view: no pending suggestions, no comments), its brief and its template, and the live
/// sections whose nodes that text holds, recreated through the same steps as a template's: the content gets the new
/// section IDs, the collab service creates the document, then the sections are created within the <c>live_sections</c>
/// limit. Each copy keeps its section's settings, inputs and what it last read, but asks first
/// (<see cref="LiveSection.CopyFor"/>), and its Add new items entries come along. Images of documents are copied as files
/// of the copy (within <c>storage_mb</c>); the workspace's own files are shown as they are. The copy of a restricted
/// document is restricted too, to the caller (C16.9). Comments, versions, shares and stars stay with the original, and nobody is told again about the mentions the copy holds. If a step fails, what was
/// made is removed again.
/// </summary>
public sealed class DocumentDuplicator(
    DocumentCreator creator,
    DocumentRestriction restriction,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileStore store,
    DocumentFileCopies fileCopies,
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    IDocumentMentionRepository mentions,
    ISectionEmbedRepository embeds,
    ICollabClient collab,
    IOptions<LiveSectionsOptions> sectionOptions,
    TimeProvider time,
    ILogger<DocumentDuplicator> logger)
{
    /// <summary>The copy's title when none is given: "Copy of" and the original's, cut to the longest a title may be.</summary>
    public static string DefaultTitle(string title) => TextCut.Prefix($"Copy of {title.Trim()}", Document.MaxTitleLength).TrimEnd();

    /// <exception cref="LimitReachedException">Too many live sections, or too little file storage left, for the copy.</exception>
    public async Task<Document> DuplicateAsync(
        WorkspaceCaller caller, Document original, Project project, string title, CancellationToken cancellationToken)
    {
        CollabRender render;
        try
        {
            render = await collab.RenderReaderAsync(original.Id, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
        var references = DuplicateContent.Read(render.Content);

        // The sections the text holds and that still exist; a node without one is left as plain blocks.
        var rows = (await sections.ListByDocumentAsync(original.Id, cancellationToken)).ToDictionary(s => s.Id);
        var originals = references.SectionIds.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
        var sectionIds = originals.ToDictionary(s => s.Id, _ => Guid.NewGuid());
        var workspaceEntitlements = caller.Workspace.PlanAt(time);
        if (originals.Count > 0)
            workspaceEntitlements.RequireRoom(EntitlementKeys.Limits.LiveSections,
                await sections.CountInWorkspaceAsync(caller.Workspace.Id, cancellationToken) + originals.Count - 1);

        // Files uploaded for a document go when it goes: the copy gets its own. Files of the workspace stay shared.
        var toCopy = await fileCopies.PlanAsync(caller, references.FileIds, cancellationToken);

        Document? document = null;
        try
        {
            var fileIds = new Dictionary<Guid, Guid>();
            document = await creator.CreateAsync(caller, project, title, async (created, ct) =>
            {
                // Before it has any content.
                if (original.Restricted)
                {
                    await restriction.RestrictAsync(created, [caller.User.Id], caller.User.Id, ct);
                    await documents.SaveChangesAsync(ct);
                }
                foreach (var info in toCopy)
                {
                    if (await fileCopies.CopyAsync(caller, info, created.Id, ct) is { } copy)
                        fileIds[info.Id] = copy.Id;
                }
                return CollabContent.FromJson(DuplicateContent.Rewrite(render.Content, sectionIds, fileIds));
            }, CollabCreateReason.Created, original.TemplateKey, cancellationToken);

            if (!string.IsNullOrEmpty(original.Brief))
            {
                document.SetBrief(original.Brief);
                await documents.SaveChangesAsync(cancellationToken);
            }

            var copies = await CopySectionsAsync(caller, document, originals, sectionIds, cancellationToken);
            var values = await embeds.ListKeptValuesAsync(original.Id, cancellationToken);
            await embeds.KeepValuesAsync(document.Id, values.Select(id => sectionIds.GetValueOrDefault(id, id)).ToList(), cancellationToken);
            await SettleMentionsAsync(document, references.MentionedUserIds);

            logger.LogInformation("Duplicated document {OriginalId} as {DocumentId} in project {ProjectId}: {Sections} live sections, {Files} files",
                original.Id, document.Id, project.Id, copies, fileIds.Count);
            return document;
        }
        catch
        {
            if (document is not null)
                await CleanUpAsync(document);
            throw;
        }
    }

    /// <summary>The copies of the sections, within the <c>live_sections</c> limit, then their Add new items entries.</summary>
    private async Task<int> CopySectionsAsync(
        WorkspaceCaller caller, Document document, IReadOnlyList<LiveSection> originals, IReadOnlyDictionary<Guid, Guid> sectionIds,
        CancellationToken cancellationToken)
    {
        if (originals.Count == 0)
            return 0;
        // A section's waiting suggestions aren't copied: the copy catches up on what they would have changed.
        var pending = await suggestions.ListPendingIdsBySectionsAsync(originals.Select(s => s.Id).ToList(), cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var debounce = sectionOptions.Value.Debounce;
        var copies = originals.Select(s => s.CopyFor(document.Id, sectionIds[s.Id], caller.User.Id, now,
            id => sectionIds.GetValueOrDefault(id, id), catchUp: pending.ContainsKey(s.Id), debounce)).ToList();

        await sections.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            caller.Workspace.PlanAt(time).RequireRoom(EntitlementKeys.Limits.LiveSections,
                await sections.CountInWorkspaceAsync(caller.Workspace.Id, ct) + copies.Count - 1);
            foreach (var copy in copies)
                await sections.AddAsync(copy, ct);
            await sections.SaveChangesAsync(ct);
        }, cancellationToken);

        foreach (var section in originals)
        {
            var items = await sections.ListItemsAsync(section.Id, cancellationToken: cancellationToken);
            if (items.Count == 0)
                continue;
            var waiting = pending.GetValueOrDefault(section.Id) ?? [];
            await sections.AddItemsAsync(sectionIds[section.Id],
                items.Select(i => i.CopyFor(sectionIds[section.Id], i.SuggestionId is { } by && waiting.Contains(by))).ToList(), cancellationToken);
        }
        return copies.Count;
    }

    /// <summary>
    /// Records the people the copy mentions as told, before the mention sweep reads it (it waits for a projection to
    /// settle): they were told about the original, and a copy isn't news. Best effort.
    /// </summary>
    private async Task SettleMentionsAsync(Document document, IReadOnlyList<Guid> userIds)
    {
        if (userIds.Count == 0)
            return;
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var userId in userIds)
            {
                await mentions.TryAddAsync(new DocumentMention(document.Id, userId, now), CancellationToken.None);
                await mentions.TryMarkNotifiedAsync(document.Id, userId, now, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't record the mentions of duplicated document {DocumentId}; the sweep may tell those people", document.Id);
        }
    }

    private async Task CleanUpAsync(Document document)
    {
        try
        {
            var objects = await files.ListStorageKeysByDocumentAsync(document.Id, CancellationToken.None);
            await sections.DeleteByDocumentAsync(document.Id, CancellationToken.None);
            await collab.TryDeleteDocumentAsync(document.Id, logger, CancellationToken.None);
            await documents.DeleteAsync(document, CancellationToken.None);
            await documents.SaveChangesAsync(CancellationToken.None);
            if (objects.Count > 0)
                await store.DeleteObjectsAsync(objects, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't remove what a failed duplicate made (document {DocumentId})", document.Id);
        }
    }
}
