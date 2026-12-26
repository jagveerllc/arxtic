using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Archives;

/// <summary>
/// Imports a zip of Markdown and HTML files into a project (CONTRACTS C48.2): Notion, Obsidian and Outline exports,
/// and Arxtic's own. Each file becomes a document (title from front matter, its first heading or its file name),
/// through the collab service like any import; the images it shows become files of the first document that shows
/// them; links between the files become links between the new documents. An Arxtic archive's manifest also brings
/// back its documents' briefs, their live sections (set to ask first, within the workspace's limit) and the sources
/// they read where that is safe (C48.3). Every entry left out is in the report with its reason. Ids come from the
/// archive (<see cref="ArchiveIds"/>), so a retried job skips what an earlier attempt created.
/// </summary>
public sealed class ArchiveImporter(
    ICollabClient collab,
    DocumentCreator creator,
    DocumentRestriction restriction,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileStore store,
    WorkspaceStorage storage,
    ILiveSectionRepository sections,
    IAccessControlService access,
    IOptions<ArchivesOptions> options,
    IOptions<StorageOptions> storageOptions,
    ArchiveSections archiveSections,
    ArchiveSources archiveSources,
    ILogger<ArchiveImporter> logger)
{
    private static readonly StringComparer Paths = ArchivePaths.Comparer;
    private static readonly HashSet<string> MarkdownExtensions = [".md", ".markdown"];
    private static readonly HashSet<string> HtmlExtensions = [".html", ".htm"];
    private static readonly HashSet<string> ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp"];
    private static readonly HashSet<string> ImageTypes = [FileTypes.Png, FileTypes.Jpeg, FileTypes.Gif, FileTypes.Webp];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <exception cref="InvalidArchiveException">The zip is refused whole, or it has nothing to import.</exception>
    public async Task<ArchiveReport> ImportAsync(
        Archive archive, WorkspaceCaller caller, Project project, ZipArchive zip, long archiveLength,
        Func<int, int, Task> progress, CancellationToken cancellationToken)
    {
        var listing = ArchiveZip.Inspect(zip, archiveLength);
        var entries = new Dictionary<string, ZipArchiveEntry>(Paths);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;
            if (ArchiveZip.NormalizePath(entry.FullName) is { Length: > 0 } path)
                entries[path] = entry;
        }

        var report = new ReportBuilder();
        var manifest = await ReadManifestAsync(entries, cancellationToken);
        var manifestDocuments = new Dictionary<string, ManifestDocument>(Paths);
        foreach (var document in manifest?.Projects.SelectMany(p => p.Documents) ?? [])
            manifestDocuments.TryAdd(document.Path, document);

        // ---- What the archive holds
        var documentPaths = new List<string>();
        var images = new HashSet<string>(Paths);
        foreach (var info in listing.OrderBy(i => i.Path, StringComparer.Ordinal))
        {
            var path = info.Path;
            if (Ignored(path) || (manifest is not null && Paths.Equals(path, ArchiveManifest.FileName)))
                continue;
            var extension = ArchivePaths.Extension(path);
            if (MarkdownExtensions.Contains(extension) || HtmlExtensions.Contains(extension))
                documentPaths.Add(path);
            else if (ImageExtensions.Contains(extension))
                images.Add(path);
            else
                report.Skip(path, extension switch
                {
                    ".zip" => "A zip inside the archive: unzip it and import its files.",
                    ".csv" => "Databases (CSV files) aren't imported.",
                    _ => "Not a Markdown, HTML or image file."
                });
        }
        if (documentPaths.Count == 0)
            throw new InvalidArchiveException("The archive has no Markdown or HTML files to import.");
        var max = options.Value.MaxImportDocuments;
        foreach (var extra in documentPaths.Skip(max))
            report.Skip(extra, $"Over the limit of {max} documents for one import.");
        documentPaths = documentPaths.Take(max).ToList();

        // ---- Ids and names, decided before anything is created
        var plan = documentPaths.ToDictionary(p => p, p => ArchiveIds.For(archive.Id, "document:" + p), Paths);
        var oldDocuments = new Dictionary<Guid, Guid>();
        foreach (var path in documentPaths)
            if (manifestDocuments.TryGetValue(path, out var md))
                oldDocuments.TryAdd(md.Id, plan[path]);
        var byName = new Dictionary<string, string>(Paths);
        foreach (var path in documentPaths)
            byName.TryAdd(ArchivePaths.BaseName(path), path);
        var imagesByName = new Dictionary<string, string>(Paths);
        foreach (var path in images.OrderBy(p => p, StringComparer.Ordinal))
            imagesByName.TryAdd(ArchivePaths.FileName(path), path);

        // ---- Live sections and sources (C48.3)
        var sectionIds = await archiveSections.PlanAsync(archive, caller, documentPaths, manifestDocuments, report, cancellationToken);
        var sourceIds = await archiveSources.RecreateAsync(caller, project, manifest, manifestDocuments, documentPaths, sectionIds, report, cancellationToken);

        var context = new ImportContext(archive, caller, project, entries, plan, oldDocuments, byName, imagesByName,
            manifestDocuments, sectionIds, sourceIds, report);

        var done = await documents.GetByIdsAsync(plan.Values.ToList(), cancellationToken);
        var existing = done.ToDictionary(d => d.Id);
        if (existing.Count > 0)
        {
            var pathById = images.ToDictionary(path => ImageId(archive, path));
            foreach (var file in await files.ListInfoAsync(pathById.Keys, cancellationToken))
                if (file.DocumentId is { } holder)
                    context.EarlierImages[pathById[file.Id]] = holder;
        }
        await progress(0, documentPaths.Count);
        for (var i = 0; i < documentPaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = documentPaths[i];
            if (existing.TryGetValue(plan[path], out var earlier) && await CompletedEarlierAsync(earlier, cancellationToken))
                await ResumeAsync(context, path, earlier, cancellationToken);
            else
                await ImportFileAsync(context, path, cancellationToken);
            await progress(i + 1, documentPaths.Count);
        }

        await archiveSections.ConnectAsync(context, cancellationToken);
        foreach (var image in images.Where(i => !context.UsedImages.Contains(i)))
            report.Skip(image, "No imported document shows this image.");

        logger.LogInformation(
            "Imported archive {ArchiveId} into project {ProjectId}: {Documents} documents, {Files} files, {Sections} live sections, {Sources} sources, {Skipped} skipped",
            archive.Id, project.Id, context.CreatedDocuments.Count, context.FilesStored, context.SectionsCreated, sourceIds.Created, report.Count);
        return report.Build() with
        {
            Documents = context.CreatedDocuments.Count,
            Files = context.FilesStored,
            LiveSections = context.SectionsCreated,
            Sources = sourceIds.Created,
            Created = context.CreatedDocuments.Take(ArchiveReport.MaxListed).ToList()
        };
    }

    /// <summary>Folders and files the import never reads: macOS resource forks, hidden files and folders.</summary>
    private static bool Ignored(string path) =>
        path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || path.Split('/').Any(s => s.StartsWith('.'));

    private static async Task<ArchiveManifest?> ReadManifestAsync(Dictionary<string, ZipArchiveEntry> entries, CancellationToken cancellationToken)
    {
        if (!entries.TryGetValue(ArchiveManifest.FileName, out var entry) || entry.Length > ArchiveManifest.MaxBytes)
            return null;
        return ArchiveManifest.TryRead(await ArchiveZip.ReadAsync(entry, ArchiveManifest.MaxBytes, cancellationToken));
    }

    /// <summary>A document an earlier attempt of this import created whole (its row and its content); one left half-made is removed.</summary>
    private async Task<bool> CompletedEarlierAsync(Document document, CancellationToken cancellationToken)
    {
        if (await documents.GetProjectionAsync(document.Id, cancellationToken) is not null)
            return true;
        await sections.DeleteByDocumentAsync(document.Id, cancellationToken);
        var objects = await files.ListStorageKeysByDocumentAsync(document.Id, cancellationToken);
        await documents.DeleteAsync(document, cancellationToken);
        await documents.SaveChangesAsync(cancellationToken);
        if (objects.Count > 0)
            await store.DeleteObjectsAsync(objects, CancellationToken.None);
        return false;
    }

    /// <summary>
    /// Counts what an earlier attempt already created for this document, so the rest of the import treats it like one
    /// it just made: its live sections get their inputs, the images it stored are reused, and its brief is set if the
    /// attempt stopped before that.
    /// </summary>
    private async Task ResumeAsync(ImportContext context, string path, Document document, CancellationToken cancellationToken)
    {
        context.ManifestDocuments.TryGetValue(path, out var described);
        var stored = context.EarlierImages.Where(image => image.Value == document.Id).Select(image => image.Key).ToList();
        foreach (var image in stored)
            context.StoredImages.TryAdd(image, ImageId(context.Archive, image));
        context.UsedImages.UnionWith(stored);
        var restored = await sections.ListByDocumentAsync(document.Id, cancellationToken);
        context.CreatedSections.AddRange(restored.Select(s => (s, described)));
        if (document.Brief is null && await documents.GetByIdAsync(document.Id, cancellationToken) is { } tracked)
            await SetBriefAsync(tracked, described, cancellationToken);
        context.Created(path, document, restored.Count, stored.Count);
    }

    private async Task SetBriefAsync(Document document, ManifestDocument? described, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(described?.Brief))
            return;
        document.SetBrief(TextCut.Prefix(described.Brief.Trim(), Document.MaxBriefLength));
        await documents.SaveChangesAsync(cancellationToken);
    }

    private static Guid ImageId(Archive archive, string path) => ArchiveIds.For(archive.Id, "image:" + path);

    // ---- One file

    private async Task ImportFileAsync(ImportContext context, string path, CancellationToken cancellationToken)
    {
        var entry = context.Entries[path];
        if (entry.Length > ImportDocumentCommand.MaxBytes)
        {
            context.Report.Skip(path, $"Larger than the {ImportDocumentCommand.MaxBytes / (1024 * 1024)} MiB an imported file may be.");
            return;
        }
        string text;
        try
        {
            text = StrictUtf8.GetString(await ArchiveZip.ReadAsync(entry, ImportDocumentCommand.MaxBytes, cancellationToken));
        }
        catch (DecoderFallbackException)
        {
            context.Report.Skip(path, "Not UTF-8 text.");
            return;
        }
        if (text.StartsWith('﻿'))
            text = text[1..];

        var html = HtmlExtensions.Contains(ArchivePaths.Extension(path));
        context.ManifestDocuments.TryGetValue(path, out var described);
        string title;
        string content;
        if (html)
        {
            title = ArchiveTitles.Clean(described?.Title) ?? ArchiveTitles.FromHtml(text, path);
            content = text;
        }
        else
        {
            (title, content) = ArchiveTitles.FromMarkdown(text, path);
            title = ArchiveTitles.Clean(described?.Title) ?? title;
        }

        CollabImportWithRefs converted;
        try
        {
            converted = await collab.ImportWithRefsAsync(html ? CollabFormat.Html : CollabFormat.Markdown, content, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            context.Report.Skip(path, $"The file couldn't be converted: {TextCut.Prefix(refusal.Detail.Trim(), 200)}");
            return;
        }

        var targets = Resolve(context, path, converted.Refs, out var wantedImages);
        var documentId = context.Plan[path];
        var stored = new Dictionary<string, Guid>(Paths);
        var createdSections = new List<LiveSection>();
        ArchiveContent? rewriter = null;
        Document document;
        try
        {
            document = await creator.CreateAsync(context.Caller, context.Project, title, async (created, ct) =>
            {
                // Before it has any content. The people it was shared with aren't in an archive.
                if (described?.Restricted == true)
                {
                    await restriction.RestrictAsync(created, [context.Caller.User.Id], context.Caller.User.Id, ct);
                    await documents.SaveChangesAsync(ct);
                }
                await StoreImagesAsync(context, path, created, wantedImages, targets, stored, ct);
                var sectionMap = await archiveSections.CreateAsync(context, path, described, created, createdSections, ct);
                rewriter = new ArchiveContent
                {
                    Targets = targets,
                    Sections = sectionMap,
                    Documents = context.OldDocuments,
                    KeepDocument = id => context.KnownDocument(id),
                    KeepUser = id => context.KnownUser(id)
                };
                var json = JsonNode.Parse(converted.Json.GetRawText(), documentOptions: new JsonDocumentOptions { MaxDepth = 1024 })!;
                await context.PrepareMentionsAsync(json, documents, access, ct);
                var rewritten = rewriter.Rewrite(json);
                using var parsed = JsonDocument.Parse(rewritten.ToJsonString(), new JsonDocumentOptions { MaxDepth = 1024 });
                return CollabContent.FromJson(parsed.RootElement.Clone());
            }, CollabCreateReason.Import, templateKey: null, documentId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (createdSections.Count > 0)
                await sections.DeleteByDocumentAsync(documentId, CancellationToken.None);
            // The collab service or the store being down is worth a retry of the whole job; a refusal of this file isn't.
            if (ex is CollabUnavailableException or StorageUnavailableException || ex is not (ProblemException or ValidationException))
                throw;
            context.Report.Skip(path, $"The document couldn't be created: {TextCut.Prefix(ex.Message, 200)}");
            return;
        }

        await SetBriefAsync(document, described, cancellationToken);
        foreach (var (image, fileId) in stored)
            context.StoredImages.TryAdd(image, fileId);
        context.UsedImages.UnionWith(wantedImages);
        context.CreatedSections.AddRange(createdSections.Select(s => (s, described)));
        if (rewriter is { DroppedLinks: > 0 } links)
            context.Report.Skip(path, links.DroppedLinks == 1
                ? "A link points outside the archive or to a file that isn't a document; its text is kept."
                : $"{links.DroppedLinks} links point outside the archive or to files that aren't documents; their text is kept.");
        if (rewriter is { UnwrappedSections: > 0 } unwrapped)
            context.Report.Skip(path, unwrapped.UnwrappedSections == 1
                ? "A live section's content was kept as plain text."
                : $"{unwrapped.UnwrappedSections} live sections' content was kept as plain text.");
        context.Created(path, document, createdSections.Count, stored.Count);
    }

    /// <summary>Each reference of a file: the document or image of the archive it points to; refs left out of the map go.</summary>
    private static Dictionary<string, ArchiveTarget> Resolve(ImportContext context, string from, IReadOnlyList<CollabImportRef> refs, out HashSet<string> wantedImages)
    {
        var targets = new Dictionary<string, ArchiveTarget>(StringComparer.Ordinal);
        wantedImages = new HashSet<string>(Paths);
        foreach (var reference in refs)
        {
            if (!reference.Ref.StartsWith(ArchiveContent.ImportPrefix, StringComparison.Ordinal))
                continue;
            var path = reference.Wiki ? ResolveWiki(context, reference) : ResolvePath(context, from, reference);
            if (path is null)
                continue;
            if (reference.IsImage)
            {
                if (ImageExtensions.Contains(ArchivePaths.Extension(path)) && context.Entries.ContainsKey(path))
                {
                    wantedImages.Add(path);
                    targets[reference.Ref] = new ArchiveTarget.Image(Guid.Empty); // The file id comes once it is stored.
                    context.ImageRefs[(from, reference.Ref)] = path;
                }
            }
            else if (context.Plan.TryGetValue(path, out var documentId))
                targets[reference.Ref] = new ArchiveTarget.Document(documentId);
        }
        return targets;
    }

    private static string? ResolvePath(ImportContext context, string from, CollabImportRef reference)
    {
        var target = reference.Target.StartsWith('/') ? ArchivePaths.Resolve("root", reference.Target.TrimStart('/')) : ArchivePaths.Resolve(from, reference.Target);
        if (target is null)
            return null;
        if (context.Entries.ContainsKey(target))
            return context.Entries.Keys.First(k => Paths.Equals(k, target));
        // Obsidian and others link to a note without its extension.
        return !reference.IsImage && context.Plan.ContainsKey(target + ".md") ? target + ".md" : null;
    }

    private static string? ResolveWiki(ImportContext context, CollabImportRef reference)
    {
        var name = reference.Target;
        var hash = name.IndexOf('#');
        if (hash >= 0)
            name = name[..hash];
        name = name.Trim();
        if (name.Length == 0)
            return null;
        if (reference.IsImage)
            return context.ImagesByName.GetValueOrDefault(ArchivePaths.FileName(name));
        // [[folder/Note]] names a path from the vault's root; [[Note]] the first note with that name.
        foreach (var candidate in new[] { name, name + ".md" })
            if (context.Plan.ContainsKey(candidate))
                return context.Plan.Keys.First(k => Paths.Equals(k, candidate));
        return context.ByName.GetValueOrDefault(ArchivePaths.BaseName(name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? name : name + ".md"));
    }

    /// <summary>
    /// Stores the images a file shows as files of the new document (an image another document of this import already
    /// stored is reused), within <c>Storage:MaxFileBytes</c> and the workspace's storage; the rest are left out.
    /// </summary>
    private async Task StoreImagesAsync(
        ImportContext context, string from, Document created, HashSet<string> wanted, Dictionary<string, ArchiveTarget> targets,
        Dictionary<string, Guid> stored, CancellationToken cancellationToken)
    {
        var maxBytes = storageOptions.Value.MaxFileBytes;
        long pending = 0;
        foreach (var path in wanted.OrderBy(p => p, StringComparer.Ordinal))
        {
            if (context.StoredImages.ContainsKey(path))
                continue;
            var entry = context.Entries[path];
            if (entry.Length > maxBytes)
            {
                context.Report.Skip(path, $"Larger than the {maxBytes / (1024 * 1024)} MiB a file may be.");
                continue;
            }
            var data = await ArchiveZip.ReadAsync(entry, maxBytes, cancellationToken);
            var contentType = FileTypes.Detect(data, claimedType: null, ArchivePaths.FileName(path));
            if (contentType is null || !ImageTypes.Contains(contentType))
            {
                context.Report.Skip(path, "Not a PNG, JPEG, GIF or WebP image.");
                continue;
            }
            if (!await storage.FitsAsync(context.Caller.Workspace, pending + data.LongLength, cancellationToken))
            {
                context.Report.Skip(path, "Left out: this workspace has used its file storage.");
                continue;
            }
            var file = new DocumentFile(context.Caller.Workspace.Id, created.Id,
                FileNames.WithExtensionFor(FileNames.Clean(ArchivePaths.FileName(path), "image"), contentType), contentType, data.LongLength,
                context.Caller.User.Id, ImageId(context.Archive, path));
            await store.StoreAsync(file, data, cancellationToken);
            await files.AddAsync(file, cancellationToken);
            pending += data.LongLength;
            stored[path] = file.Id;
        }
        if (stored.Count > 0)
            await files.SaveChangesAsync(cancellationToken);

        foreach (var (reference, target) in targets.ToList())
        {
            if (target is not ArchiveTarget.Image)
                continue;
            var path = context.ImageRefs[(from, reference)];
            if (stored.TryGetValue(path, out var fileId) || context.StoredImages.TryGetValue(path, out fileId))
                targets[reference] = new ArchiveTarget.Image(fileId);
            else
                targets.Remove(reference);
        }
    }
}
