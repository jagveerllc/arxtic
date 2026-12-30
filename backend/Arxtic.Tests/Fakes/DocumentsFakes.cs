using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arxtic.Tests.Fakes;

/// <summary>Documents in memory, with the projections a collab service would have written.</summary>
public sealed class InMemoryDocumentRepository : IDocumentRepository
{
    public List<Document> Documents { get; } = [];
    public Dictionary<Guid, (Projection Projection, DateTime UpdatedAt)> Projections { get; } = [];
    public int SaveCount { get; private set; }

    public Task<Document?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Documents.FirstOrDefault(d => d.Id == id));

    public Task<Guid?> ClaimPurgeDueAsync(
        DateTime now, DateTime trashedBefore, DateTime claimedBefore, CancellationToken cancellationToken = default)
    {
        var due = Documents.Where(d => d.Purging ? d.UpdatedAt < claimedBefore : d.DeletedAt < trashedBefore)
            .OrderBy(d => d.UpdatedAt).ThenBy(d => d.Id).FirstOrDefault();
        due?.BeginPurge(now);
        return Task.FromResult(due?.Id);
    }

    public Task<IReadOnlyList<Document>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Document>>(Documents.Where(d => ids.Contains(d.Id)).ToList());

    public Task<IReadOnlyList<Document>> ListAsync(DocumentListQuery query, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Document>>(Matching(query).Take(query.Limit ?? int.MaxValue).ToList());

    public Task<ListPage<Document>> ListPageAsync(
        DocumentListQuery query, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
        Task.FromResult(Matching(query).Page(d => d.Id, cursor, limit));

    private IEnumerable<Document> Matching(DocumentListQuery query) =>
        Documents
            .Where(d => d.WorkspaceId == query.WorkspaceId && d.IsTrashed == query.Trashed && !query.Hidden.Contains(d.Id))
            .Where(d => query.ProjectId is null || d.ProjectId == query.ProjectId)
            .Where(d => string.IsNullOrWhiteSpace(query.TitleContains) || d.Title.Contains(query.TitleContains.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(d => query.Ids is null || query.Ids.Contains(d.Id))
            .OrderByDescending(d => d.LastEditedAt ?? d.UpdatedAt).ThenBy(d => d.Id);

    public Task<IReadOnlyDictionary<Guid, DocumentContentSummary>> GetContentSummariesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DocumentContentSummary>>(Projections
            .Where(p => documentIds.Contains(p.Key))
            .ToDictionary(p => p.Key, p => new DocumentContentSummary(p.Key, p.Value.Projection.Sections.Count, p.Value.Projection.WordCount)));

    public Task<Projection?> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Projections.TryGetValue(documentId, out var p) ? p.Projection : null);

    public Task<string?> GetStateHashAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Projections.TryGetValue(documentId, out var p) ? p.Projection.StateHash : null);

    public Task AddAsync(Document document, CancellationToken cancellationToken = default)
    {
        Documents.Add(document);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Document document, CancellationToken cancellationToken = default)
    {
        Documents.Remove(document);
        Projections.Remove(document.Id);
        return Task.CompletedTask;
    }

    public Task UpdateHeaderAsync(Document document, Action edit, CancellationToken cancellationToken = default)
    {
        edit();
        return SaveChangesAsync(cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        SaveCount++;
        return Task.CompletedTask;
    }
}

/// <summary>
/// <see cref="ICollabClient"/> for tests: records calls, can fail on demand, and on create writes a projection (one
/// paragraph block per non-empty Markdown line) to <see cref="Store"/> when one is set, as the collab service would.
/// </summary>
public sealed class FakeCollabClient : ICollabClient
{
    public List<string> Calls { get; } = [];
    public Dictionary<Guid, CollabContent?> Created { get; } = [];

    /// <summary>Thrown by the next calls while set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>With <see cref="Failure"/>: how many calls fail before the rest succeed; null for all of them.</summary>
    public int? FailuresLeft { get; set; }

    public InMemoryDocumentRepository? Store { get; set; }
    public Dictionary<Guid, Projection> LiveProjections { get; } = [];

    /// <summary>Runs after a create, for example to write the rows the collab service would.</summary>
    public Func<Guid, Projection, Task>? OnCreate { get; set; }

    public static Projection ProjectionOf(string? markdown, params Guid[] sectionIds)
    {
        var lines = (markdown ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var blocks = lines.Select((line, i) => new ProjectionBlock($"b{i}", "paragraph", null, line, line, $"h{i}", [])).ToList();
        var sections = sectionIds.Select((id, i) => new ProjectionSection(id, $"s{i}", [])).ToList();
        return new Projection(1, "hash", [], sections, blocks, [], [], lines.Sum(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
    }

    public async Task<Projection> CreateDocumentAsync(Guid documentId, CollabContent? content, CollabCreateReason reason, CancellationToken cancellationToken = default)
    {
        Record($"create {documentId} {reason}");
        Created[documentId] = content;
        var projection = ProjectionOf(content?.Markdown);
        Store?.Projections.Add(documentId, (projection, DateTime.UtcNow));
        if (OnCreate is not null)
            await OnCreate(documentId, projection);
        return projection;
    }

    public Task<Projection> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record($"projection {documentId}");
        return Task.FromResult(LiveProjections.GetValueOrDefault(documentId)
            ?? Store?.Projections.GetValueOrDefault(documentId).Projection ?? ProjectionOf(null));
    }

    public Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken = default)
    {
        request.EnsureValid();
        Record($"patch {documentId}");
        return Task.FromResult(new CollabPatchResult(Enumerable.Range(0, request.Edits.Count).ToList(), [], ProjectionOf(null), null));
    }

    public Task<CollabResolveResult> ResolveSuggestionAsync(Guid documentId, Guid suggestionId, CollabResolveRequest request, CancellationToken cancellationToken = default)
    {
        Record($"resolve {documentId} {suggestionId} {request.Action}");
        return Task.FromResult(new CollabResolveResult([], ProjectionOf(null), null));
    }

    public Task<CollabUndoResult> UndoSuggestionAsync(
        Guid documentId, Guid suggestionId, IReadOnlyList<string> blocks, Guid userId, CancellationToken cancellationToken = default)
    {
        Record($"undo {documentId} {suggestionId}");
        return Task.FromResult(new CollabUndoResult(blocks, ProjectionOf(null)));
    }

    public Task<Projection> AddLiveSectionAsync(Guid documentId, CollabLiveSectionRequest request, CancellationToken cancellationToken = default)
    {
        Record($"live-section {documentId} {request.SectionId}");
        return Task.FromResult(ProjectionOf(null, request.SectionId));
    }

    public Task<Projection> RemoveLiveSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default)
    {
        Record($"remove-live-section {documentId} {sectionId}");
        return Task.FromResult(ProjectionOf(null));
    }

    public Task<int> SetValuesAsync(Guid documentId, IReadOnlyDictionary<Guid, string> values, CancellationToken cancellationToken = default)
    {
        Record($"values {documentId} {string.Join(" ", values.Select(v => $"{v.Key}={v.Value}"))}");
        return Task.FromResult(values.Count);
    }

    public Task<CollabVersionRef> NameVersionAsync(Guid documentId, string name, Guid userId, CancellationToken cancellationToken = default)
    {
        Record($"version {documentId} {name}");
        if (RecordVersion is not null)
            return RecordVersion(documentId, DocumentVersionReason.Named, name, userId);
        var recorded = VersionStore?.Add(documentId, DocumentVersionReason.Named, name, userId);
        return Task.FromResult(recorded is null ? new CollabVersionRef(Guid.NewGuid(), 2) : new CollabVersionRef(recorded.Id, recorded.Number));
    }

    public Task<CollabVersionRef> MakeReportAsync(Guid documentId, string name, CancellationToken cancellationToken = default)
    {
        Record($"report {documentId} {name}");
        return RecordVersion!(documentId, DocumentVersionReason.Report, name, Guid.Empty);
    }

    public async Task<CollabRestoreResult> RestoreAsync(Guid documentId, Guid versionId, Guid userId, CancellationToken cancellationToken = default)
    {
        Record($"restore {documentId} {versionId}");
        CollabVersionRef version;
        if (RecordVersion is not null)
        {
            version = await RecordVersion(documentId, DocumentVersionReason.Restore, null, userId);
        }
        else
        {
            var recorded = VersionStore?.Add(documentId, DocumentVersionReason.Restore, null, userId);
            version = recorded is null ? new CollabVersionRef(Guid.NewGuid(), 3) : new CollabVersionRef(recorded.Id, recorded.Number);
        }
        return new CollabRestoreResult(version, ProjectionOf(null));
    }

    /// <summary>Records a named or restore version, for example with SQL as the collab service would; wins over <see cref="VersionStore"/>.</summary>
    public Func<Guid, DocumentVersionReason, string?, Guid, Task<CollabVersionRef>>? RecordVersion { get; set; }

    /// <summary>Records named and restore versions here when set, as the collab service would.</summary>
    public InMemoryDocumentVersionRepository? VersionStore { get; set; }

    public List<(CollabFormat Format, string Content)> Imports { get; } = [];

    /// <summary>The <c>fileUrl</c> templates exports were asked for, in order.</summary>
    public List<string?> ExportFileUrls { get; } = [];

    public Task<CollabFile> ExportAsync(Guid documentId, CollabFormat format, string? fileUrl = null, CancellationToken cancellationToken = default)
    {
        Record($"export {documentId} {format}");
        ExportFileUrls.Add(fileUrl);
        var images = string.Concat(ExportImages.Select(id => $"<img data-file-id=\"{id}\" src=\"{fileUrl?.Replace("{id}", id.ToString())}\">"));
        return Task.FromResult(format == CollabFormat.Html
            ? new CollabFile(System.Text.Encoding.UTF8.GetBytes("<h2>Pricing</h2><p>Starter $12</p>" + images), "text/html; charset=utf-8", null)
            : new CollabFile("## Pricing\n\nStarter $12\n"u8.ToArray(), "text/markdown; charset=utf-8", null));
    }

    public Task<JsonElement> ImportAsync(CollabFormat format, string content, CancellationToken cancellationToken = default)
    {
        Record($"import {format}");
        Imports.Add((format, content));
        return Task.FromResult(JsonDocument.Parse("""{"type":"doc","content":[{"type":"paragraph"}]}""").RootElement);
    }

    public Task DisconnectAsync(Guid documentId, Guid? userId = null, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        Record($"disconnect {documentId}");
        IssuedBefore.Add(issuedBefore);
        lock (Calls)
            Disconnects.Add((documentId, userId, issuedBefore));
        return Task.CompletedTask;
    }

    /// <summary>The <c>issuedBefore</c> of each disconnect, in order.</summary>
    public List<DateTimeOffset?> IssuedBefore { get; } = [];

    public Func<Guid, Task>? OnDelete { get; set; }

    public Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record($"delete {documentId}");
        return OnDelete?.Invoke(documentId) ?? Task.CompletedTask;
    }

    public Task DisconnectWorkspaceUserAsync(Guid workspaceId, Guid userId, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        Record($"disconnect-user {workspaceId} {userId}");
        IssuedBefore.Add(issuedBefore);
        return Task.CompletedTask;
    }

    // ---- Access changes and public pages (CONTRACTS C7, C16.7, C21) ----

    /// <summary>Each <c>userIds</c> disconnect, in order: the users (sorted) and <c>issuedBefore</c>.</summary>
    public List<(Guid DocumentId, IReadOnlyList<Guid> UserIds, DateTimeOffset IssuedBefore)> UserDisconnects { get; } = [];

    /// <summary>Each single-user or document-wide disconnect, in order, with its <c>issuedBefore</c>.</summary>
    public List<(Guid DocumentId, Guid? UserId, DateTimeOffset? IssuedBefore)> Disconnects { get; } = [];

    public Task DisconnectUsersAsync(Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset issuedBefore, CancellationToken cancellationToken = default)
    {
        if (userIds.Count is 0 or > ICollabClient.MaxDisconnectUsers)
            throw new ArgumentException("A disconnect names 1 to 1000 users.", nameof(userIds));
        Record($"disconnect-users {documentId} {userIds.Count}");
        lock (Calls)
            UserDisconnects.Add((documentId, userIds.Order().ToList(), issuedBefore));
        return Task.CompletedTask;
    }

    /// <summary>Public renders by document (C21); a document without one renders as one paragraph.</summary>
    public Dictionary<Guid, CollabRender> Renders { get; } = [];

    public Task<CollabRender> RenderPublicAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record($"render {documentId}");
        var stateHash = Store?.Projections.GetValueOrDefault(documentId).Projection?.StateHash;
        return Task.FromResult(Renders.TryGetValue(documentId, out var render)
            ? render with { StateHash = render.StateHash ?? stateHash }
            : new CollabRender(JsonDocument.Parse("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Starter is $12"}]}]}""").RootElement, "render-1", stateHash));
    }

    /// <summary>
    /// Reader renders by document (C18); a document without one renders what it was created with: its JSON, else its
    /// Markdown's lines as paragraphs, else one paragraph.
    /// </summary>
    public Dictionary<Guid, CollabRender> ReaderRenders { get; } = [];

    public Task<CollabRender> RenderReaderAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record($"render-reader {documentId}");
        if (ReaderRenders.TryGetValue(documentId, out var render))
            return Task.FromResult(render);
        var content = Created.GetValueOrDefault(documentId);
        if (content?.Json is { } json)
            return Task.FromResult(new CollabRender(json, "render-reader"));
        var lines = (content?.Markdown ?? "Starter is $12").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var doc = new { type = "doc", content = lines.Select(l => new { type = "paragraph", content = new[] { new { type = "text", text = l } } }).ToArray() };
        return Task.FromResult(new CollabRender(JsonSerializer.SerializeToElement(doc), "render-reader"));
    }

    /// <summary>File ids an HTML export shows as images, through its <c>fileUrl</c> template.</summary>
    public List<Guid> ExportImages { get; } = [];

    // ---- Comment marks and person suggestions (CONTRACTS C19.3, C20.3) ----

    /// <summary>The comment anchors added, in order.</summary>
    public List<(Guid DocumentId, CollabCommentAnchor Anchor)> CommentAnchors { get; } = [];

    /// <summary>The person suggestions registered, in order.</summary>
    public List<(Guid DocumentId, Guid SuggestionId, Guid UserId)> Registered { get; } = [];

    public Task<CollabCommentResult> AddCommentAsync(Guid documentId, CollabCommentAnchor anchor, CancellationToken cancellationToken = default)
    {
        Record($"comment-add {documentId} {anchor.ThreadId}");
        CommentAnchors.Add((documentId, anchor));
        return Task.FromResult(new CollabCommentResult(
            new[] { anchor.Start.Block, anchor.End.Block }.Distinct().ToList(), anchor.Quote, ProjectionOf(null)));
    }

    public Task<Projection> RemoveCommentAsync(Guid documentId, Guid threadId, CancellationToken cancellationToken = default)
    {
        Record($"comment-remove {documentId} {threadId}");
        return Task.FromResult(ProjectionOf(null));
    }

    public Task RegisterSuggestionAsync(Guid documentId, Guid suggestionId, Guid userId, CancellationToken cancellationToken = default)
    {
        Record($"register {documentId} {suggestionId} {userId}");
        Registered.Add((documentId, suggestionId, userId));
        return Task.CompletedTask;
    }

    // ---- DOCX import and export (CONTRACTS C7, C24) ----

    /// <summary>What a DOCX import answers; by default one empty paragraph, no images, no warnings.</summary>
    public CollabDocxImport DocxImport { get; set; } =
        new(JsonDocument.Parse("""{"type":"doc","content":[{"type":"paragraph"}]}""").RootElement, [], []);

    /// <summary>The files DOCX imports were given, in order.</summary>
    public List<byte[]> DocxImports { get; } = [];

    /// <summary>The DOCX exports asked for, in order, with the images each carried.</summary>
    public List<(Guid DocumentId, IReadOnlyDictionary<Guid, CollabExportImage> Images)> DocxExports { get; } = [];

    /// <summary>What a DOCX export answers: a ZIP signature, then this.</summary>
    public static readonly byte[] DocxExportBytes = [0x50, 0x4B, 3, 4, .. "docx"u8];

    public Task<CollabDocxImport> ImportDocxAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        Record("import Docx");
        DocxImports.Add(content);
        return Task.FromResult(DocxImport);
    }

    public Task<byte[]> ExportDocxAsync(Guid documentId, IReadOnlyDictionary<Guid, CollabExportImage> images, CancellationToken cancellationToken = default)
    {
        Record($"export {documentId} Docx");
        DocxExports.Add((documentId, images));
        return Task.FromResult(DocxExportBytes);
    }

    // ---- Transclusion (CONTRACTS C42.2, C42.3) ----

    /// <summary>Section renders by document, view and section; any other is 404 <c>section-not-found</c>.</summary>
    public Dictionary<(Guid DocumentId, CollabRenderView View, Guid SectionId), CollabSectionRender> SectionRenders { get; } = [];

    /// <summary>Seeds a section's render in both views: one paragraph per text, hashed over the texts.</summary>
    public CollabSectionRender SeedSection(Guid documentId, Guid sectionId, params string[] paragraphs)
    {
        var blocks = string.Join(",", paragraphs.Select(p => $$"""{"type":"paragraph","content":[{"type":"text","text":{{JsonSerializer.Serialize(p)}}}]}"""));
        var render = new CollabSectionRender(JsonDocument.Parse($"[{blocks}]").RootElement.Clone(), "r" + string.Join("|", paragraphs).GetHashCode().ToString("x8"));
        SectionRenders[(documentId, CollabRenderView.Reader, sectionId)] = render;
        SectionRenders[(documentId, CollabRenderView.Public, sectionId)] = render;
        return render;
    }

    public Task<CollabSectionRender> RenderSectionAsync(Guid documentId, CollabRenderView view, Guid sectionId, CancellationToken cancellationToken = default)
    {
        Record($"render-section {documentId} {view} {sectionId}");
        return SectionRenders.TryGetValue((documentId, view, sectionId), out var render)
            ? Task.FromResult(render with { StateHash = render.StateHash ?? Store?.Projections.GetValueOrDefault(documentId).Projection?.StateHash })
            : throw new CollabRequestException(CollabErrorKind.SectionNotFound, 404, "The document has no live section with this ID.");
    }

    /// <summary>
    /// An archive file's import (C48.2), as the collab service does it for Markdown: one block per non-empty line; a
    /// line that is only <c>![alt](target)</c> is an image, <c>[text](target)</c> a link and <c>[[Name]]</c> a wikilink.
    /// Each relative target (no scheme, not <c>/</c> or <c>#</c>) is a placeholder <c>arxtic-import:&lt;n&gt;</c>
    /// listed in the refs; other targets stay as written. HTML is one paragraph of its text.
    /// </summary>
    public Task<CollabImportWithRefs> ImportWithRefsAsync(CollabFormat format, string content, CancellationToken cancellationToken = default)
    {
        Record($"import-refs {format}");
        Imports.Add((format, content));
        if (Failure is { } failure && (FailuresLeft is null || FailuresLeft-- > 0))
            throw failure;
        var refs = new List<CollabImportRef>();
        string Ref(string kind, string target, bool wiki = false)
        {
            var isRelative = !System.Text.RegularExpressions.Regex.IsMatch(target, "^[A-Za-z][A-Za-z0-9+.-]*:") && !target.StartsWith('/') && !target.StartsWith('#');
            if (!isRelative)
                return target;
            var placeholder = $"arxtic-import:{refs.Count}";
            refs.Add(new CollabImportRef(placeholder, kind, target, wiki));
            return placeholder;
        }

        var blocks = new System.Text.Json.Nodes.JsonArray();
        var text = format == CollabFormat.Html ? System.Text.RegularExpressions.Regex.Replace(content, "<[^>]*>", " ") : content;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var image = System.Text.RegularExpressions.Regex.Match(line, @"^!\[([^\]]*)\]\(([^)\s]+)\)$");
            if (format == CollabFormat.Markdown && image.Success)
            {
                blocks.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "image",
                    ["attrs"] = new System.Text.Json.Nodes.JsonObject { ["fileId"] = Ref("image", image.Groups[2].Value), ["alt"] = image.Groups[1].Value }
                });
                continue;
            }
            var inline = new System.Text.Json.Nodes.JsonArray();
            var rest = line;
            var pattern = new System.Text.RegularExpressions.Regex(@"\[\[([^\]]+)\]\]|\[([^\]]*)\]\(([^)\s]+)\)");
            var at = 0;
            foreach (var match in format == CollabFormat.Markdown ? pattern.Matches(rest) : Enumerable.Empty<System.Text.RegularExpressions.Match>())
            {
                if (match.Index > at)
                    inline.Add(TextNode(rest[at..match.Index], null));
                var wiki = match.Groups[1].Success;
                var label = wiki ? match.Groups[1].Value : match.Groups[2].Value;
                inline.Add(TextNode(label, Ref("link", wiki ? match.Groups[1].Value : match.Groups[3].Value, wiki)));
                at = match.Index + match.Length;
            }
            if (at < rest.Length)
                inline.Add(TextNode(rest[at..], null));
            blocks.Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "paragraph", ["content"] = inline });
        }
        var doc = new System.Text.Json.Nodes.JsonObject { ["type"] = "doc", ["content"] = blocks };
        return Task.FromResult(new CollabImportWithRefs(JsonDocument.Parse(doc.ToJsonString()).RootElement, refs));

        static System.Text.Json.Nodes.JsonObject TextNode(string value, string? href)
        {
            var node = new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = value };
            if (href is not null)
                node["marks"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "link",
                    ["attrs"] = new System.Text.Json.Nodes.JsonObject { ["href"] = href }
                });
            return node;
        }
    }

    /// <summary>The posted exports (C42.3), in order.</summary>
    public List<(Guid DocumentId, CollabExportRequest Request)> PostedExports { get; } = [];

    /// <summary>
    /// A posted export: the same file as <see cref="ExportAsync"/> or <see cref="ExportDocxAsync"/>, then each embed's
    /// text (or the placeholder) as a line, and in HTML its images through <c>fileUrl</c>, as the collab service writes them.
    /// </summary>
    public Task<CollabFile> ExportWithEmbedsAsync(Guid documentId, CollabExportRequest request, CancellationToken cancellationToken = default)
    {
        Record($"export-posted {documentId} {request.Format}");
        PostedExports.Add((documentId, request));
        if (request.Format == CollabFormat.Docx)
            return Task.FromResult(new CollabFile(DocxExportBytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", null));
        var text = new System.Text.StringBuilder(request.Format == CollabFormat.Html ? "<h2>Pricing</h2><p>Starter $12</p>" : "## Pricing\n\nStarter $12\n");
        foreach (var id in ExportImages)
            if (request.Format == CollabFormat.Html)
                text.Append($"<img data-file-id=\"{id}\" src=\"{request.FileUrl?.Replace("{id}", id.ToString())}\">");
        foreach (var (_, embed) in request.Embeds)
        {
            var words = embed.Content is { } content ? Texts(content) : ["Embedded section not available."];
            foreach (var word in words)
                text.Append(request.Format == CollabFormat.Html ? $"<p>{System.Net.WebUtility.HtmlEncode(word)}</p>" : $"\n{word}\n");
            if (request.Format == CollabFormat.Html && embed.Content is { } blocks)
                foreach (var fileId in ImageIds(blocks))
                    text.Append($"<img data-file-id=\"{fileId}\" src=\"{request.FileUrl?.Replace("{id}", fileId)}\">");
        }
        var type = request.Format == CollabFormat.Html ? "text/html; charset=utf-8" : "text/markdown; charset=utf-8";
        return Task.FromResult(new CollabFile(System.Text.Encoding.UTF8.GetBytes(text.ToString()), type, null));

        static List<string> Texts(JsonElement node)
        {
            var found = new List<string>();
            Walk(node);
            return found;
            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Array)
                    foreach (var child in e.EnumerateArray())
                        Walk(child);
                else if (e.ValueKind == JsonValueKind.Object)
                {
                    if (e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        found.Add(t.GetString()!);
                    if (e.TryGetProperty("content", out var c))
                        Walk(c);
                }
            }
        }

        static List<string> ImageIds(JsonElement node)
        {
            var found = new List<string>();
            Walk(node);
            return found;
            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Array)
                    foreach (var child in e.EnumerateArray())
                        Walk(child);
                else if (e.ValueKind == JsonValueKind.Object)
                {
                    if (e.TryGetProperty("type", out var t) && t.GetString() == "image" && e.TryGetProperty("attrs", out var a)
                        && a.TryGetProperty("fileId", out var f) && f.ValueKind == JsonValueKind.String)
                        found.Add(f.GetString()!);
                    if (e.TryGetProperty("content", out var c))
                        Walk(c);
                }
            }
        }
    }

    /// <summary>Every call, failed ones included.</summary>
    public int Attempts { get; private set; }

    private void Record(string call)
    {
        lock (Calls)
        {
            Attempts++;
            if (Failure is not null && FailuresLeft is not 0)
            {
                FailuresLeft--;
                throw Failure;
            }
            Calls.Add(call);
        }
    }
}

/// <summary>Versions in memory, as the collab service would have recorded them.</summary>
public sealed class InMemoryDocumentVersionRepository : IDocumentVersionRepository
{
    public List<DocumentVersionContent> Versions { get; } = [];

    public DocumentVersionInfo Add(Guid documentId, DocumentVersionReason reason, string? name = null, params Guid[] editors)
    {
        var info = new DocumentVersionInfo(
            Guid.NewGuid(), documentId, Versions.Count(v => v.Version.DocumentId == documentId) + 1, reason, name, null, editors, null,
            DateTime.UtcNow);
        Versions.Add(new DocumentVersionContent(info, $$$"""{"type":"doc","content":[{"type":"paragraph","attrs":{"id":"p{{{info.Number}}}"}}]}""", $"Version {info.Number}"));
        return info;
    }

    /// <summary>A version holding <paramref name="contentJson"/>, the document's full ProseMirror JSON.</summary>
    public DocumentVersionInfo AddContent(Guid documentId, string contentJson)
    {
        var info = Add(documentId, DocumentVersionReason.Auto);
        var index = Versions.FindIndex(v => v.Version.Id == info.Id);
        Versions[index] = Versions[index] with { ContentJson = contentJson };
        return info;
    }

    public Task<IReadOnlyList<DocumentVersionInfo>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentVersionInfo>>(Versions.Select(v => v.Version).Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.Number).ToList());

    public Task<IReadOnlyList<DocumentVersionSummary>> ListSummariesAsync(
        Guid documentId, int? beforeNumber, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentVersionSummary>>(Versions.Select(v => v.Version)
            .Where(v => v.DocumentId == documentId && (beforeNumber == null || v.Number < beforeNumber))
            .OrderByDescending(v => v.Number).Take(limit)
            .Select(v => new DocumentVersionSummary(v.Id, v.Number, v.CreatedAt, v.Reason, v.Name))
            .ToList());

    public Task<IReadOnlyList<DocumentVersionInfo>> ListReportsAsync(Guid documentId, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentVersionInfo>>(Versions.Select(v => v.Version)
            .Where(v => v.DocumentId == documentId && v.Reason == DocumentVersionReason.Report)
            .OrderByDescending(v => v.Number).Take(limit).ToList());

    public Task<DocumentVersionInfo?> GetAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Versions.Select(v => v.Version).FirstOrDefault(v => v.DocumentId == documentId && v.Id == versionId));

    public Task<DocumentVersionContent?> GetContentAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Versions.FirstOrDefault(v => v.Version.DocumentId == documentId && v.Version.Id == versionId));

    public Task<int> PruneAsync(DateTime createdBefore, int keepLatest, CancellationToken cancellationToken = default)
    {
        var latest = Versions.GroupBy(v => v.Version.DocumentId).ToDictionary(g => g.Key, g => g.Max(v => v.Version.Number));
        return Task.FromResult(Versions.RemoveAll(v => v.Version.CreatedAt < createdBefore && v.Version.Name is null
            && v.Version.Number <= latest[v.Version.DocumentId] - keepLatest));
    }

    /// <summary>Moves a version's creation time (pruning tests).</summary>
    public void Age(Guid versionId, DateTime createdAt)
    {
        var index = Versions.FindIndex(v => v.Version.Id == versionId);
        Versions[index] = Versions[index] with { Version = Versions[index].Version with { CreatedAt = createdAt } };
    }
}

public sealed class InMemoryDocumentFileRepository : IDocumentFileRepository
{
    public List<DocumentFile> Files { get; } = [];

    public Task<DocumentFile?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Files.FirstOrDefault(f => f.Id == id));

    public Task<IReadOnlyList<string>> ListStorageKeysByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Files.Where(f => f.DocumentId == documentId && f.StorageKey != null).Select(f => f.StorageKey!).ToList());

    public Task<IReadOnlyList<DocumentFileInfo>> ListInfoAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentFileInfo>>(Files.Where(f => ids.Contains(f.Id)).Select(DocumentFileInfo.Of).ToList());

    public Task<long> TotalBytesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Files.Where(f => f.WorkspaceId == workspaceId).Sum(f => f.SizeBytes));

    public Task AddAsync(DocumentFile file, CancellationToken cancellationToken = default)
    {
        Files.Add(file);
        return Task.CompletedTask;
    }

    public Exception? SaveFailure { get; set; }
    public Task SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveFailure is { } error ? Task.FromException(error) : Task.CompletedTask;
}

/// <summary>An object store in memory; <see cref="Failure"/> makes every call fail.</summary>
public sealed class InMemoryObjectStore : IObjectStore
{
    public Dictionary<string, (byte[] Content, string ContentType)> Objects { get; } = [];
    public List<string> Deleted { get; } = [];
    public bool Failure { get; set; }

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        Fail();
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        Objects[key] = (copy.ToArray(), contentType);
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        Fail();
        return Objects.TryGetValue(key, out var stored)
            ? Task.FromResult<Stream>(new MemoryStream(stored.Content))
            : throw new StorageUnavailableException("missing");
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Fail();
        Objects.Remove(key);
        Deleted.Add(key);
        return Task.CompletedTask;
    }

    public async Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        Fail();
        foreach (var key in Objects.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            await DeleteAsync(key, cancellationToken);
    }

    private void Fail()
    {
        if (Failure)
            throw new StorageUnavailableException("The object store couldn't do it.");
    }
}

/// <summary>Search results set by the test; records the last request.</summary>
public sealed class FakeDocumentSearch : IDocumentSearch
{
    public List<SearchMatch> Results { get; } = [];
    public (SearchScope Scope, SearchTerms Terms)? LastRequest { get; private set; }

    public Task<IReadOnlyList<SearchMatch>> SearchAsync(
        SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken = default)
    {
        LastRequest = (scope, terms);
        return Task.FromResult<IReadOnlyList<SearchMatch>>(Results.Take(limit).ToList());
    }

    public Task<IReadOnlyDictionary<string, string>> ClosestWordsAsync(
        SearchScope scope, IReadOnlyCollection<string> words, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
}

/// <summary>Never answers a disconnect, and ignores its token while waiting; it only records the cancellation.</summary>
public sealed class HangingCollabClient : ICollabClient
{
    private int _started;
    private int _canceled;
    public int Started => Volatile.Read(ref _started);
    public int TokenCanceled => Volatile.Read(ref _canceled);

    public Task DisconnectWorkspaceUserAsync(Guid workspaceId, Guid userId, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _started);
        cancellationToken.Register(() => Interlocked.Increment(ref _canceled));
        return new TaskCompletionSource().Task;
    }

    public Task<Arxtic.Domain.Documents.Projection> CreateDocumentAsync(Guid documentId, CollabContent? content, CollabCreateReason reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Arxtic.Domain.Documents.Projection> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabResolveResult> ResolveSuggestionAsync(Guid documentId, Guid suggestionId, CollabResolveRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabUndoResult> UndoSuggestionAsync(Guid documentId, Guid suggestionId, IReadOnlyList<string> blocks, Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Arxtic.Domain.Documents.Projection> AddLiveSectionAsync(Guid documentId, CollabLiveSectionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Arxtic.Domain.Documents.Projection> RemoveLiveSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<int> SetValuesAsync(Guid documentId, IReadOnlyDictionary<Guid, string> values, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabVersionRef> NameVersionAsync(Guid documentId, string name, Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabVersionRef> MakeReportAsync(Guid documentId, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabRestoreResult> RestoreAsync(Guid documentId, Guid versionId, Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabFile> ExportAsync(Guid documentId, CollabFormat format, string? fileUrl = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<System.Text.Json.JsonElement> ImportAsync(CollabFormat format, string content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DisconnectAsync(Guid documentId, Guid? userId = null, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    // ---- Access changes and public pages (CONTRACTS C7, C16.7, C21) ----
    public Task DisconnectUsersAsync(Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset issuedBefore, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabRender> RenderPublicAsync(Guid documentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabRender> RenderReaderAsync(Guid documentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();


    // ---- Comment marks and person suggestions (CONTRACTS C19.3, C20.3) ----
    public Task<CollabCommentResult> AddCommentAsync(Guid documentId, CollabCommentAnchor anchor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Arxtic.Domain.Documents.Projection> RemoveCommentAsync(Guid documentId, Guid threadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task RegisterSuggestionAsync(Guid documentId, Guid suggestionId, Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    // ---- DOCX import and export (CONTRACTS C7, C24) ----
    public Task<CollabDocxImport> ImportDocxAsync(byte[] content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<byte[]> ExportDocxAsync(Guid documentId, IReadOnlyDictionary<Guid, CollabExportImage> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabSectionRender> RenderSectionAsync(Guid documentId, CollabRenderView view, Guid sectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CollabFile> ExportWithEmbedsAsync(Guid documentId, CollabExportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/// <summary><see cref="CollabRetries"/> over one collab client, retrying after the given delays (by default never).</summary>
public static class TestCollabRetries
{
    public static CollabRetries Over(ICollabClient collab, ILogger<CollabRetries>? logger = null, params TimeSpan[] delays) =>
        Over(collab, logger, CollabRetries.DefaultMaxPending, delays);

    public static CollabRetries Over(ICollabClient collab, ILogger<CollabRetries>? logger, int maxPending, params TimeSpan[] delays) =>
        new(new ServiceCollection().AddSingleton(collab).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, logger ?? NullLogger<CollabRetries>.Instance)
        {
            Delays = delays,
            MaxPending = maxPending
        };
}

/// <summary>
/// People's starred and recent documents in memory (CONTRACTS C12.1), over <see cref="InMemoryDocumentRepository"/>'s
/// documents, as the SQL joins them: lists leave out documents in the trash and those that are gone.
/// </summary>
public sealed class InMemoryPersonalDocumentRepository(InMemoryDocumentRepository documents) : IPersonalDocumentRepository
{
    public List<DocumentStar> Stars { get; } = [];
    public List<DocumentVisit> Visits { get; } = [];

    public Task<bool> StarAsync(DocumentStar star, CancellationToken cancellationToken = default)
    {
        lock (Stars)
        {
            if (Stars.Any(s => s.UserId == star.UserId && s.DocumentId == star.DocumentId))
                return Task.FromResult(false);
            Stars.Add(star);
            return Task.FromResult(true);
        }
    }

    public Task<bool> UnstarAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default)
    {
        lock (Stars)
            return Task.FromResult(Stars.RemoveAll(s => s.UserId == userId && s.DocumentId == documentId) > 0);
    }

    public Task<int> CountStarsAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default)
    {
        lock (Stars)
            return Task.FromResult(Stars.Count(s => s.UserId == userId && s.WorkspaceId == workspaceId && Exists(s.DocumentId)));
    }

    public Task<DateTime?> StarredAtAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default)
    {
        lock (Stars)
            return Task.FromResult(Stars.FirstOrDefault(s => s.UserId == userId && s.DocumentId == documentId)?.StarredAt);
    }

    public Task<IReadOnlyList<Document>> ListStarredAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default)
    {
        lock (Stars)
            return Task.FromResult(Join(Stars.Where(s => s.UserId == userId && s.WorkspaceId == workspaceId)
                .Select(s => (s.DocumentId, At: s.StarredAt)), hidden, limit));
    }

    public Task RecordVisitAsync(DocumentVisit visit, CancellationToken cancellationToken = default)
    {
        lock (Visits)
        {
            var existing = Visits.FirstOrDefault(v => v.UserId == visit.UserId && v.DocumentId == visit.DocumentId);
            if (existing is null || existing.VisitedAt < visit.VisitedAt)
            {
                if (existing is not null)
                    Visits.Remove(existing);
                Visits.Add(visit);
            }
            var dropped = Visits.Where(v => v.UserId == visit.UserId && v.WorkspaceId == visit.WorkspaceId)
                .OrderByDescending(v => v.VisitedAt).ThenBy(v => v.DocumentId).Skip(DocumentVisit.KeptPerWorkspace).ToList();
            foreach (var old in dropped)
                Visits.Remove(old);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Document>> ListRecentAsync(
        Guid userId, Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default)
    {
        lock (Visits)
            return Task.FromResult(Join(Visits.Where(v => v.UserId == userId && v.WorkspaceId == workspaceId)
                .Select(v => (v.DocumentId, At: v.VisitedAt)), hidden, limit));
    }

    public Task<int> DeleteForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        int count;
        lock (Stars)
            count = Stars.RemoveAll(s => s.UserId == userId);
        lock (Visits)
            count += Visits.RemoveAll(v => v.UserId == userId);
        return Task.FromResult(count);
    }

    private bool Exists(Guid documentId) => documents.Documents.Any(d => d.Id == documentId);

    private IReadOnlyList<Document> Join(IEnumerable<(Guid DocumentId, DateTime At)> rows, IReadOnlyCollection<Guid> hidden, int limit) =>
        rows.OrderByDescending(r => r.At).ThenBy(r => r.DocumentId)
            .Select(r => documents.Documents.FirstOrDefault(d => d.Id == r.DocumentId))
            .Where(d => d is { IsTrashed: false } && !hidden.Contains(d.Id))
            .Take(limit)
            .ToList()!;
}

/// <summary>
/// Document reviews in memory (C12.2). The reminder scan reads <see cref="Documents"/> when set (a document in the
/// trash, or one it doesn't hold, is left out), like the SQL's join; without it every owned review is a candidate.
/// </summary>
public sealed class InMemoryDocumentReviewRepository : IDocumentReviewRepository
{
    public List<DocumentReview> Reviews { get; } = [];
    public List<DocumentVerification> Verifications { get; } = [];
    public List<ProjectReviewSettings> Projects { get; } = [];
    public InMemoryDocumentRepository? Documents { get; set; }

    public Task<DocumentReview?> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Reviews.FirstOrDefault(r => r.DocumentId == documentId));

    public Task<IReadOnlyDictionary<Guid, DocumentReview>> GetManyAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DocumentReview>>(Reviews.Where(r => documentIds.Contains(r.DocumentId)).ToDictionary(r => r.DocumentId));

    public Task AddAsync(DocumentReview review, CancellationToken cancellationToken = default)
    {
        if (Reviews.Any(r => r.DocumentId == review.DocumentId))
            throw new InvalidOperationException("The document already has a review row.");
        Reviews.Add(review);
        return Task.CompletedTask;
    }

    public Task AddVerificationAsync(DocumentVerification verification, CancellationToken cancellationToken = default)
    {
        Verifications.Add(verification);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DocumentVerification>> ListVerificationsAsync(Guid documentId, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentVerification>>(Verifications.Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.VerifiedAt).ThenBy(v => v.Id).Take(limit).ToList());

    public Task<ProjectReviewSettings?> GetProjectSettingsAsync(Guid projectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Projects.FirstOrDefault(p => p.ProjectId == projectId));

    public Task<IReadOnlyDictionary<Guid, int>> GetProjectIntervalsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(Projects.Where(p => projectIds.Contains(p.ProjectId) && p.IntervalDays is not null)
            .ToDictionary(p => p.ProjectId, p => p.IntervalDays!.Value));

    public Task AddProjectSettingsAsync(ProjectReviewSettings settings, CancellationToken cancellationToken = default)
    {
        Projects.Add(settings);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> ListOwnedAsync(Guid workspaceId, Guid ownerUserId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Reviews.Where(r => r.WorkspaceId == workspaceId && r.OwnerUserId == ownerUserId)
            .Select(r => r.DocumentId).ToList());

    public Task<IReadOnlyList<ReviewReminderCandidate>> ListRemindersDueAsync(DateTime now, int limit, CancellationToken cancellationToken = default)
    {
        var candidates = new List<(ReviewReminderCandidate Candidate, DateTime DueAt)>();
        foreach (var review in Reviews.Where(r => r.OwnerUserId is not null))
        {
            var document = Documents?.Documents.FirstOrDefault(d => d.Id == review.DocumentId);
            if (Documents is not null && document is not { IsTrashed: false })
                continue;
            var projectDays = document is null ? null : Projects.FirstOrDefault(p => p.ProjectId == document.ProjectId)?.IntervalDays;
            var (days, _) = DocumentReview.EffectiveInterval(review.IntervalDays, projectDays);
            if (review.ReminderDue(now, days) is { } due)
                candidates.Add((new ReviewReminderCandidate(review, projectDays), due.DueAt));
        }
        return Task.FromResult<IReadOnlyList<ReviewReminderCandidate>>(candidates.OrderBy(c => c.DueAt).ThenBy(c => c.Candidate.Review.DocumentId)
            .Take(limit).Select(c => c.Candidate).ToList());
    }

    /// <summary>What the sweep finds; the SQL's own rules are tested on PostgreSQL.</summary>
    public List<DocumentCheckCandidate> ChecksDue { get; } = [];

    public Task<IReadOnlyList<DocumentCheckCandidate>> ListChecksDueAsync(DateTime now, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentCheckCandidate>>(ChecksDue);

    public Task<bool> TryMarkRemindedAsync(
        Guid documentId, Guid ownerUserId, DateTime dueAt, ReviewReminder reminder, CancellationToken cancellationToken = default)
    {
        var review = Reviews.FirstOrDefault(r => r.DocumentId == documentId && r.OwnerUserId == ownerUserId);
        if (review is null || (review.RemindedDueAt == dueAt && (review.RemindedStage == reminder || review.RemindedStage == ReviewReminder.Overdue)))
            return Task.FromResult(false);
        Reminded(review, dueAt, reminder);
        return Task.FromResult(true);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Moves the document's review back in time by <paramref name="by"/> (its owner's start, verification and reminder),
    /// as if all of it had happened that much earlier.
    /// </summary>
    public void Backdate(Guid documentId, TimeSpan by)
    {
        var review = Reviews.Single(r => r.DocumentId == documentId);
        foreach (var name in new[] { nameof(DocumentReview.OwnerSince), nameof(DocumentReview.VerifiedAt), nameof(DocumentReview.RemindedDueAt) })
        {
            var property = typeof(DocumentReview).GetProperty(name)!;
            if (property.GetValue(review) is DateTime at)
                property.SetValue(review, at - by);
        }
        foreach (var verification in Verifications.Where(v => v.DocumentId == documentId))
            typeof(DocumentVerification).GetProperty(nameof(DocumentVerification.VerifiedAt))!.SetValue(verification, verification.VerifiedAt - by);
    }

    /// <summary>Sets the private reminder fields, as the SQL update does.</summary>
    private static void Reminded(DocumentReview review, DateTime dueAt, ReviewReminder reminder)
    {
        typeof(DocumentReview).GetProperty(nameof(DocumentReview.RemindedDueAt))!.SetValue(review, dueAt);
        typeof(DocumentReview).GetProperty(nameof(DocumentReview.RemindedStage))!.SetValue(review, reminder);
    }
}
