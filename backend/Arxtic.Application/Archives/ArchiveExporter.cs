using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Sources;
using Arxtic.Domain.Archives;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Archives;

/// <summary>
/// Writes a project, or every project of a workspace, as a zip (CONTRACTS C48.1): a folder per project, a Markdown
/// file per document (C2, with YAML front matter for its title and live section markers), the images it shows in a
/// folder named after it, links between the archive's documents and to its images as relative paths, and
/// <c>arxtic.json</c> with what an import needs to recreate live sections and sources. Documents in the trash are left
/// out; each document is exported as the requester sees it (its embedded sections too, C42.5).
/// </summary>
public sealed class ArchiveExporter(
    IProjectRepository projects,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileStore store,
    ILiveSectionRepository sections,
    ISourceRepository sources,
    ICollabClient collab,
    IDocumentAccessResolver access,
    DocumentShareGrants shares,
    SectionEmbedResolver embeds,
    TimeProvider time,
    ILogger<ArchiveExporter> logger)
{
    /// <summary>The most paths one document's export names (the collab service's cap, C7).</summary>
    public const int MaxPathsPerDocument = 10_000;

    private static readonly HashSet<string> Compressed = [FileTypes.Png, FileTypes.Jpeg, FileTypes.Gif, FileTypes.Webp, FileTypes.Pdf];

    public static string AppVersion { get; } = ResolveVersion();

    /// <summary>The download name of an export: <c>&lt;workspace&gt;[-&lt;project&gt;]-&lt;date&gt;.zip</c>.</summary>
    public static string FileNameFor(Workspace workspace, Project? project, DateTime now) =>
        ArchivePaths.Segment($"{workspace.Slug}{(project is null ? "" : "-" + project.Name)}-{now:yyyy-MM-dd}", "export", 180) + ".zip";

    /// <exception cref="RuleException">404. The archive's project is gone.</exception>
    public async Task<ArchiveReport> ExportAsync(
        Archive archive, WorkspaceCaller caller, Stream output, Func<int, int, Task> progress, CancellationToken cancellationToken)
    {
        var (requester, workspace) = (caller.User, caller.Workspace);
        var chosen = await ProjectsAsync(archive, workspace, cancellationToken);
        var layout = await PlanAsync(chosen, caller, cancellationToken);
        var skipped = new List<ManifestSkip>();
        var manifestProjects = new List<ManifestProject>();
        var readSources = new HashSet<Guid>();
        int done = 0, exported = 0, filesWritten = 0, liveSections = 0;
        await progress(0, layout.Count);

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var (project, planned) in layout.Projects)
            {
                var manifestDocuments = new List<ManifestDocument>();
                foreach (var document in planned)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var written = await ExportDocumentAsync(zip, requester, workspace, document, layout, skipped, cancellationToken);
                    if (written is not null)
                    {
                        manifestDocuments.Add(written);
                        exported++;
                        filesWritten += written.Files.Count;
                        liveSections += written.LiveSections.Count;
                        foreach (var input in written.LiveSections.SelectMany(s => s.Inputs))
                            if (input.SourceId is { } sourceId)
                                readSources.Add(sourceId);
                    }
                    await progress(++done, layout.Count);
                }
                manifestProjects.Add(new ManifestProject
                {
                    Id = project.Id,
                    Name = project.Name,
                    Description = project.Description,
                    Folder = layout.Folders[project.Id],
                    Archived = project.ArchivedAt is not null,
                    Documents = manifestDocuments
                });
            }

            var manifestSources = await SourcesAsync(workspace, chosen, readSources, cancellationToken);
            var manifest = new ArchiveManifest
            {
                ExportedAt = time.GetUtcNow().UtcDateTime,
                AppVersion = AppVersion,
                Scope = archive.Scope == ArchiveScope.Workspace ? "workspace" : "project",
                Workspace = new ManifestWorkspace(workspace.Id, workspace.Name, workspace.Slug),
                Projects = manifestProjects,
                Sources = manifestSources,
                Skipped = skipped
            };
            var entry = zip.CreateEntry(ArchiveManifest.FileName, CompressionLevel.Optimal);
            await using (var stream = entry.Open())
                await JsonSerializer.SerializeAsync(stream, manifest, ArchiveManifest.Json, cancellationToken);

            logger.LogInformation(
                "Exported archive {ArchiveId}: {Documents} documents, {Files} files, {Sections} live sections, {Sources} sources, {Skipped} skipped",
                archive.Id, exported, filesWritten, liveSections, manifestSources.Count, skipped.Count);
            return new ArchiveReport
            {
                Documents = exported,
                Files = filesWritten,
                LiveSections = liveSections,
                Sources = manifestSources.Count,
                SkippedCount = skipped.Count,
                Skipped = skipped.Take(ArchiveReport.MaxListed).Select(s => new ArchiveSkip(s.Title, s.Reason)).ToList()
            };
        }
    }

    private async Task<IReadOnlyList<Project>> ProjectsAsync(Archive archive, Workspace workspace, CancellationToken cancellationToken)
    {
        if (archive.ProjectId is { } projectId)
        {
            var project = await projects.GetByIdAsync(projectId, cancellationToken);
            return project is null || project.WorkspaceId != workspace.Id
                ? throw new RuleException(404, "The project is gone.")
                : [project];
        }
        return (await projects.ListByWorkspaceAsync(workspace.Id, cancellationToken)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The path of every document that isn't hidden from the requester, decided before any is written, so each can link to
    /// the others.
    /// </summary>
    private async Task<ArchiveLayout> PlanAsync(IReadOnlyList<Project> chosen, WorkspaceCaller caller, CancellationToken cancellationToken)
    {
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        var layout = new ArchiveLayout();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ArchiveManifest.FileName };
        foreach (var project in chosen)
        {
            var folder = ArchivePaths.Unique(ArchivePaths.Segment(project.Name, "Project"), string.Empty, folders);
            layout.Folders[project.Id] = folder;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = (await documents.ListAsync(new DocumentListQuery(caller.Workspace.Id, project.Id, null, Trashed: false, hidden), cancellationToken))
                .Where(d => !d.IsTrashed)
                .OrderBy(d => d.Title, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.CreatedAt)
                .ToList();
            foreach (var document in list)
            {
                var name = ArchivePaths.Unique(ArchivePaths.Segment(document.Title, "Untitled"), ".md", names);
                // The document's images go in a folder of the same name, which no other document's file can take.
                names.Add(name[..^3]);
                layout.Documents[document.Id] = new PlannedDocument(document, project, $"{folder}/{name}", $"{folder}/{name[..^3]}");
            }
            layout.Projects.Add((project, list.Select(d => layout.Documents[d.Id]).ToList()));
        }
        return layout;
    }

    private async Task<ManifestDocument?> ExportDocumentAsync(
        ZipArchive zip, User requester, Workspace workspace, PlannedDocument planned, ArchiveLayout layout, List<ManifestSkip> skipped,
        CancellationToken cancellationToken)
    {
        var document = planned.Document;
        var caller = await access.ResolveAsync(requester.Sub, document.Id, cancellationToken);
        if (caller is null || caller.Role is null || caller.Workspace.Id != workspace.Id || caller.Document.IsTrashed)
            return null; // Gone, or moved to the trash meanwhile.

        var embedded = await embeds.ForExportAsync(caller, cancellationToken);
        var projection = embedded.Projection;

        // ---- The images it shows, written under its folder.
        var shown = projection.Files.Concat(embedded.FileIds).Distinct().ToList();
        // Access can change between planning a long archive and exporting this document.
        var ours = new List<Guid>();
        if (shown.Count > 0)
        {
            var hidden = (await shares.HiddenFromAsync(workspace.Id, caller.User.Id, caller.Role.Value, cancellationToken)).ToHashSet();
            ours.AddRange((await files.ListInfoAsync(shown, cancellationToken))
                .Where(f => DocumentFileRules.Readable(f, workspace.Id, hidden)).Select(f => f.Id));
        }
        var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writtenFiles = new List<ManifestFile>();
        foreach (var fileId in ours)
        {
            var file = await files.GetByIdAsync(fileId, cancellationToken);
            if (file is null)
                continue;
            var cleaned = FileNames.WithExtensionFor(ArchivePaths.Segment(file.Name, "file"), file.ContentType);
            var extension = Path.GetExtension(cleaned);
            var name = ArchivePaths.Unique(cleaned[..^extension.Length], extension, fileNames);
            var path = $"{planned.FilesFolder}/{name}";
            try
            {
                var entry = zip.CreateEntry(path, Compressed.Contains(file.ContentType) ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                await using var source = await store.OpenReadAsync(file, cancellationToken);
                await using var target = entry.Open();
                await source.CopyToAsync(target, cancellationToken);
            }
            catch (StorageUnavailableException ex)
            {
                logger.LogWarning("Couldn't read file {FileId} for archive export; leaving it out: {Message}", file.Id, ex.Message);
                skipped.Add(new ManifestSkip($"{document.Title}: {file.Name}", "The file couldn't be read from storage."));
                continue;
            }
            writtenFiles.Add(new ManifestFile(file.Id, file.Name, file.ContentType, file.SizeBytes, path));
        }

        // ---- The Markdown, with relative paths for its images and the archive's other documents.
        var paths = new CollabExportPaths(
            writtenFiles.ToDictionary(f => f.Id, f => ArchivePaths.Relative(planned.Path, f.Path)),
            DocumentPaths(planned, layout, MaxPathsPerDocument - writtenFiles.Count));
        CollabFile exported;
        try
        {
            exported = await collab.ExportWithEmbedsAsync(document.Id,
                new CollabExportRequest(CollabFormat.Markdown, embedded.Embeds, Paths: paths), cancellationToken);
        }
        catch (CollabRequestException refusal) when (refusal.Kind is CollabErrorKind.NotFound or CollabErrorKind.TooLargeToConvert)
        {
            skipped.Add(new ManifestSkip(document.Title, refusal.Kind == CollabErrorKind.NotFound
                ? "The document has no content yet."
                : $"Too large to export: {TextCut.Prefix(refusal.Detail.Trim(), 200)}"));
            return null;
        }
        var markdownEntry = zip.CreateEntry(planned.Path, CompressionLevel.Optimal);
        await using (var stream = markdownEntry.Open())
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"---\ntitle: {JsonSerializer.Serialize(document.Title, ArchiveManifest.Json)}\n---\n\n"), cancellationToken);
            await stream.WriteAsync(exported.Content, cancellationToken);
        }

        // ---- Its live sections' settings; their content is in the Markdown, between their markers.
        var live = (await sections.ListByDocumentAsync(document.Id, cancellationToken)).Where(s => s.Status != LiveSectionStatus.Detached).ToList();
        return new ManifestDocument
        {
            Id = document.Id,
            Title = document.Title,
            Path = planned.Path,
            Brief = document.Brief,
            Restricted = document.Restricted,
            CreatedAt = document.CreatedAt,
            UpdatedAt = document.LastEditedAt ?? document.UpdatedAt,
            Files = writtenFiles,
            LiveSections = live.Select(Describe).ToList()
        };
    }

    /// <summary>Relative paths to the archive's documents from <paramref name="from"/>: its own project's first, at most <paramref name="max"/>.</summary>
    private static Dictionary<Guid, string> DocumentPaths(PlannedDocument from, ArchiveLayout layout, int max) =>
        layout.Documents.Values
            .Where(d => d.Document.Id != from.Document.Id)
            .OrderBy(d => d.Project.Id == from.Project.Id ? 0 : 1)
            .Take(Math.Max(0, max))
            .ToDictionary(d => d.Document.Id, d => ArchivePaths.Relative(from.Path, d.Path));

    private static ManifestLiveSection Describe(LiveSection section) => new()
    {
        Id = section.Id,
        Title = section.Title,
        Instruction = section.Instruction,
        Mode = Name(section.Mode),
        Changes = Name(section.Changes),
        Rhythm = new ManifestRhythm(Name(section.RhythmKind), section.RhythmTime?.ToString("HH:mm"),
            section.RhythmWeekday is { } day ? Name(day) : null, section.RhythmTimeZone),
        AddPosition = Name(section.AddPosition),
        Paused = section.Paused,
        Model = section.AiModel,
        Inputs = section.Inputs.Select(i => i.Kind == SectionInputKind.Source
            ? new ManifestSectionInput("source", i.SourceId, null, i.Enabled)
            : new ManifestSectionInput("section", null, i.UpstreamSectionId, i.Enabled)).ToList()
    };

    /// <summary>
    /// The sources of the exported projects, and any other source of the workspace their live sections read, each
    /// with its settings as members see them: every secret left out (<see cref="ConnectionConfigRedactor"/>).
    /// </summary>
    private async Task<List<ManifestSource>> SourcesAsync(Workspace workspace, IReadOnlyList<Project> chosen, HashSet<Guid> read, CancellationToken cancellationToken)
    {
        var list = new List<Source>();
        foreach (var project in chosen)
            list.AddRange(await sources.ListByProjectAsync(project.Id, cancellationToken));
        var missing = read.Except(list.Select(s => s.Id)).ToList();
        if (missing.Count > 0)
        {
            var workspaceProjects = (await projects.ListByWorkspaceAsync(workspace.Id, cancellationToken)).Select(p => p.Id).ToHashSet();
            foreach (var id in missing)
                if (await sources.GetByIdAsync(id, cancellationToken) is { } source && workspaceProjects.Contains(source.ProjectId))
                    list.Add(source);
        }
        return list.Select(source =>
        {
            var (config, hasSecret) = ConnectionConfigRedactor.Redact(source.ConnectionConfig);
            JsonElement? settings = null;
            if (!string.IsNullOrWhiteSpace(config))
            {
                try
                {
                    using var parsed = JsonDocument.Parse(config, new JsonDocumentOptions { MaxDepth = 32 });
                    settings = parsed.RootElement.Clone();
                }
                catch (JsonException)
                {
                    settings = JsonSerializer.SerializeToElement(config);
                }
            }
            return new ManifestSource
            {
                Id = source.Id,
                ProjectId = source.ProjectId,
                Name = source.Name,
                Connector = Name(source.ConnectorType),
                CheckInterval = Name(source.CheckInterval),
                Config = settings,
                SecretsLeftOut = hasSecret || ConnectionConfigRedactor.HiddenKeys(config).Count > 0
            };
        }).ToList();
    }

    private static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static string ResolveVersion()
    {
        var version = (Assembly.GetEntryAssembly() ?? typeof(ArchiveExporter).Assembly)
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var metadata = version.IndexOf('+');
        return metadata >= 0 ? version[..metadata] : version;
    }

    private sealed record PlannedDocument(Document Document, Project Project, string Path, string FilesFolder);

    private sealed class ArchiveLayout
    {
        public Dictionary<Guid, string> Folders { get; } = [];
        public Dictionary<Guid, PlannedDocument> Documents { get; } = [];
        public List<(Project Project, List<PlannedDocument> Documents)> Projects { get; } = [];
        public int Count => Documents.Count;
    }
}
