using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;

namespace Arxtic.Tests.Fakes;

/// <summary>
/// A collab service in memory for live section tests, keeping each document as top-level blocks and live sections,
/// and behaving as C7 says:
/// <list type="bullet">
/// <item>Placement wraps adjacent top-level blocks (409 when one isn't), or inserts a section after a block or at the
/// end; unwrapping keeps the content (404 for an unknown section).</item>
/// <item>A patch with <c>supersedeIds</c> first rejects exactly those pending suggestions, only their changes in the
/// section's blocks, and lists them in <c>superseded</c>; an ID with nothing in the section is ignored (C7, C25.1).
/// Re-sending an applied suggestion id is 409
/// <c>already-applied</c>, or the stored result when <see cref="ReplayAppliedPatches"/> is set; a block that changed,
/// is gone, is outside the section or holds another pending suggestion is a conflict. Suggest mode leaves the
/// accepted view alone; direct mode applies and records two versions. A direct patch that would remove more than its
/// <c>maxDeletionShare</c> of the section's words (placeholder paragraphs left out; a block's words are what
/// <see cref="VisibleText"/> keeps of its Markdown, which never counts a word doc-core hides) is 409 <c>conflict</c>,
/// reason <c>large-deletion</c>, with nothing applied, its supersede included; otherwise it answers <c>deletion</c>, the
/// words removed of the words the section showed (C7, C25.3). <see cref="AppliedButUnstoredNext"/>
/// makes the next patch apply and then answer 503, as a collab service that couldn't store it yet does.</item>
/// <item>Resolving applies (accept) or drops (reject) a suggestion's changes on <c>blocks</c> (a replace or delete by
/// its target, an insert by the block it inserted), which is required (400 without); one that is no longer in the
/// document changes nothing. As in doc-core, the projection is the accepted view: a pending insert is only in
/// <c>suggestions[].blocks</c>, not in <c>blocks</c> or <c>sections[].blocks</c>. A patch answers <c>editBlocks</c>
/// and a resolve <c>resolvedBlocks</c> (C3).</item>
/// <item>Patches, resolves and placement on a trashed document (<see cref="Documents"/>) are 409.</item>
/// </list>
/// Projections are written to <see cref="Documents"/> when set, as the collab service would store them.
/// </summary>
public sealed partial class LiveCollabClient : ICollabClient
{
    private readonly Dictionary<Guid, Doc> _docs = [];
    private int _versions;

    /// <summary>What each suggestion's last resolve can go back to: who resolved it, the document before, and its content after.</summary>
    private readonly Dictionary<Guid, (Guid UserId, Doc Before, string After)> _undo = [];

    public List<string> Calls { get; } = [];
    public List<(Guid DocumentId, CollabPatchRequest Request)> Patches { get; } = [];
    public InMemoryDocumentRepository? Documents { get; set; }

    /// <summary>The clock stored projections are stamped with.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>When set, every applied patch is recorded here with its mode, as <c>document_applied_changes</c> is.</summary>
    public Dictionary<Guid, string>? AppliedChanges { get; set; }

    /// <summary>Thrown by the next call of a method (by name, such as <c>AddLiveSection</c>), once.</summary>
    public Dictionary<string, Exception> FailNext { get; } = [];

    /// <summary>Thrown by every call of a method (by name) while set.</summary>
    public Dictionary<string, Exception> FailAlways { get; } = [];

    /// <summary>Runs before a patch is applied: a test can edit the document "while the model ran".</summary>
    public Action<Guid>? BeforePatch { get; set; }

    /// <summary>The next patch is applied, then answers 503 (applied, not yet stored), once.</summary>
    public bool AppliedButUnstoredNext { get; set; }

    /// <summary>
    /// The next patch is applied, then this is thrown instead of its answer, once: an answer lost to a timeout
    /// (<see cref="CollabUnavailableException"/>) or to a caller that stopped waiting (<see cref="OperationCanceledException"/>).
    /// </summary>
    public Exception? AnswerLostNext { get; set; }

    /// <summary>A re-sent suggestion id answers the stored result instead of 409 <c>already-applied</c>.</summary>
    public bool ReplayAppliedPatches { get; set; }

    private readonly Dictionary<Guid, CollabPatchResult> _applied = [];

    // ---- building documents in tests ----

    /// <summary>Creates a document from lines: a line <c>[section:&lt;id&gt;]</c> opens a section, <c>[/section]</c> closes it.</summary>
    public void Seed(Guid documentId, params string[] lines)
    {
        var doc = new Doc();
        Section? open = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("[section:", StringComparison.Ordinal))
            {
                open = new Section(Guid.Parse(line[9..^1]), Id());
                doc.Entries.Add(open);
            }
            else if (line == "[/section]")
                open = null;
            else if (open is not null)
                open.Blocks.Add(new Block(Id(), line));
            else
                doc.Entries.Add(new Block(Id(), line));
        }
        _docs[documentId] = doc;
        Store(documentId);
    }

    /// <summary>The block ids of a section, or of the top level, in order.</summary>
    public IReadOnlyList<string> BlockIds(Guid documentId, Guid? sectionId = null) =>
        sectionId is { } sid
            ? _docs[documentId].Entries.OfType<Section>().First(s => s.SectionId == sid).Blocks.Select(b => b.Id).ToList()
            : _docs[documentId].Entries.OfType<Block>().Select(b => b.Id).ToList();

    /// <summary>A person edits a block (its hash changes).</summary>
    public void Edit(Guid documentId, string blockId, string markdown)
    {
        Find(_docs[documentId], blockId)!.Markdown = markdown;
        Store(documentId);
    }

    /// <summary>A person deletes a section's node (or undoes that).</summary>
    public void SetSectionPresent(Guid documentId, Guid sectionId, bool present)
    {
        var doc = _docs[documentId];
        var section = doc.Entries.OfType<Section>().FirstOrDefault(s => s.SectionId == sectionId) ?? doc.Removed.FirstOrDefault(s => s.SectionId == sectionId);
        if (section is null)
            return;
        doc.Entries.Remove(section);
        doc.Removed.Remove(section);
        if (present)
            doc.Entries.Add(section);
        else
            doc.Removed.Add(section);
        Store(documentId);
    }

    /// <summary>A client gives a block another block's ID (as a Yjs write can), so two blocks share it.</summary>
    public void ShareBlockId(Guid documentId, string blockId, string sameAs)
    {
        var doc = _docs[documentId];
        foreach (var list in doc.Entries.OfType<Section>().Select(s => s.Blocks))
        {
            var index = list.FindIndex(b => b.Id == blockId);
            if (index >= 0)
                list[index] = new Block(sameAs, list[index].Markdown);
        }
        Store(documentId);
    }

    /// <summary>The next store repairs IDs: a repeated one is replaced with a new one (C2).</summary>
    public void RepairBlockIds(Guid documentId)
    {
        var seen = new HashSet<string>();
        foreach (var list in _docs[documentId].Entries.OfType<Section>().Select(s => s.Blocks))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!seen.Add(list[i].Id))
                    list[i] = new Block(Id(), list[i].Markdown);
            }
        }
        Store(documentId);
    }

    /// <summary>
    /// A client marks a block with a suggestion's ID (through Yjs), as a delete the suggestion never made: a forged mark
    /// outside its recorded blocks.
    /// </summary>
    public void ForgeDelete(Guid documentId, Guid suggestionId, string blockId)
    {
        var doc = _docs[documentId];
        if (!doc.Pending.TryGetValue(suggestionId, out var changes))
            doc.Pending[suggestionId] = changes = [];
        changes.Add(new Change("delete", blockId, null, Id()));
        Store(documentId);
    }

    /// <summary>People delete every block a suggestion touched.</summary>
    public void DeleteSuggestionText(Guid documentId, Guid suggestionId)
    {
        _docs[documentId].Pending.Remove(suggestionId);
        Store(documentId);
    }

    public string MarkdownOf(Guid documentId, Guid sectionId) =>
        string.Join("\n", _docs[documentId].Entries.OfType<Section>().First(s => s.SectionId == sectionId).Blocks.Select(b => b.Markdown));

    public static string Hash(string markdown) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(TypeOf(markdown) + "\n" + markdown.Trim())));

    // ---- ICollabClient ----

    public Task<Projection> CreateDocumentAsync(Guid documentId, CollabContent? content, CollabCreateReason reason, CancellationToken cancellationToken = default)
    {
        Record("Create", $"create {documentId} {reason}");
        Created[documentId] = content;
        // As the collab service does, <!-- live:<id> --> … <!-- /live --> becomes a live section's node; JSON content keeps
        // its top-level blocks (as their text) and live sections.
        var lines = content?.Json is { } json
            ? LinesOf(json)
            : (content?.Markdown ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.StartsWith("<!-- live:", StringComparison.Ordinal) && l.EndsWith(" -->", StringComparison.Ordinal) ? $"[section:{l[10..^4]}]"
                    : l == "<!-- /live -->" ? "[/section]" : l)
                .ToArray();
        Seed(documentId, lines.Length == 0 ? [""] : lines);
        return Task.FromResult(ProjectionOf(documentId));
    }

    /// <summary>The content each create was given, by document.</summary>
    public Dictionary<Guid, CollabContent?> Created { get; } = [];

    /// <summary>Seed lines from ProseMirror JSON: each top-level block's text, live sections as <c>[section:id]</c> … <c>[/section]</c>.</summary>
    private static string[] LinesOf(JsonElement json)
    {
        var lines = new List<string>();
        if (!json.TryGetProperty("content", out var top) || top.ValueKind != JsonValueKind.Array)
            return [];
        foreach (var node in top.EnumerateArray())
        {
            if (node.TryGetProperty("type", out var type) && type.GetString() == "liveSection")
            {
                lines.Add($"[section:{node.GetProperty("attrs").GetProperty("sectionId").GetString()}]");
                if (node.TryGetProperty("content", out var blocks))
                    lines.AddRange(blocks.EnumerateArray().Select(TextOf).Where(t => t.Length > 0));
                lines.Add("[/section]");
            }
            else if (TextOf(node) is { Length: > 0 } text)
                lines.Add(text);
        }
        return lines.ToArray();
    }

    private static string TextOf(JsonElement node)
    {
        if (node.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            return text.GetString()!;
        return node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? string.Concat(content.EnumerateArray().Select(TextOf))
            : string.Empty;
    }

    /// <summary>
    /// The reader view (C18) of the accepted document: each top-level block a paragraph with its ID and Markdown as its
    /// text, each live section a <c>liveSection</c> node with its blocks.
    /// </summary>
    public Task<CollabRender> RenderReaderAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record("RenderReader", $"render-reader {documentId}");
        if (!_docs.TryGetValue(documentId, out var doc))
            throw new CollabRequestException(CollabErrorKind.NotFound, 404, "Document not found.");
        static object Paragraph(Block block) => block.Markdown.Length == 0
            ? new { type = "paragraph", attrs = new { id = block.Id } }
            : new { type = "paragraph", attrs = new { id = block.Id }, content = new object[] { new { type = "text", text = block.Markdown } } };
        var content = doc.Entries.Select(entry => entry switch
        {
            Section section => new
            {
                type = "liveSection",
                attrs = new { id = section.NodeId, sectionId = section.SectionId.ToString() },
                content = section.Blocks.Select(Paragraph).ToArray()
            },
            Block block => Paragraph(block),
            _ => throw new InvalidOperationException()
        }).ToArray();
        return Task.FromResult(new CollabRender(JsonSerializer.SerializeToElement(new { type = "doc", content }), "render-reader"));
    }

    public Task<Projection> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record("GetProjection", $"projection {documentId}");
        return Task.FromResult(ProjectionOf(documentId));
    }

    public Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken = default)
    {
        request.EnsureValid();
        Record("Patch", $"patch {documentId} {request.Mode}");
        RequireChangeable(documentId);
        BeforePatch?.Invoke(documentId);
        Patches.Add((documentId, request));
        var doc = _docs[documentId];
        if (_applied.TryGetValue(request.SuggestionId, out var stored))
        {
            if (ReplayAppliedPatches)
                return Task.FromResult(stored);
            throw new CollabRequestException(CollabErrorKind.AlreadyApplied, 409, "This suggestion was already applied.");
        }
        if (request.SectionId is null)
            return Task.FromResult(DocumentPatch(documentId, doc, request));
        var section = doc.Entries.OfType<Section>().FirstOrDefault(s => s.SectionId == request.SectionId);

        // Only a section run asks for suggestions to go first, by ID and only within the section (once the patch is accepted).
        var own = section?.Blocks.Select(b => b.Id).ToHashSet() ?? [];
        var asked = request.SupersedeIds?.ToHashSet() ?? [];
        var superseded = doc.Pending
            .Where(p => p.Key != request.SuggestionId && asked.Contains(p.Key) && p.Value.Any(c => own.Contains(c.Anchor)))
            .Select(p => p.Key).ToList();
        // What a superseded suggestion keeps: its changes outside the section.
        var kept = superseded.ToDictionary(id => id, id => doc.Pending[id].Where(c => !own.Contains(c.Anchor)).ToList());
        var others = doc.Pending.Select(p => kept.TryGetValue(p.Key, out var left) ? left : p.Value).ToList();

        var applied = new List<int>();
        var conflicts = new List<CollabPatchConflict>();
        var changes = new List<Change>();
        var touched = new HashSet<string>();
        for (var i = 0; i < request.Edits.Count; i++)
        {
            var edit = request.Edits[i];
            var block = section?.Blocks.FirstOrDefault(b => b.Id == edit.Block);
            string? reason = null;
            if (section is null || block is null)
                reason = Find(doc, edit.Block) is null ? CollabConflictReasons.MissingBlock : CollabConflictReasons.OutsideSection;
            else if (others.Any(p => p.Any(c => c.Op is "replace" or "delete" && c.Anchor == block.Id)) &&
                     edit.Op is "replace" or "delete")
                reason = CollabConflictReasons.PendingSuggestion;
            else if (edit.NeedsBaseHash && (edit.BaseHash != Hash(block.Markdown) || !touched.Add(block.Id)))
                reason = CollabConflictReasons.HashMismatch;
            if (reason is not null)
            {
                conflicts.Add(new CollabPatchConflict(i, reason));
                continue;
            }
            applied.Add(i);
            changes.Add(new Change(edit.Op, block!.Id, edit.Markdown, Id()));
        }

        CollabDeletion? deletion = null;
        if (request.Mode == CollabPatchMode.Direct)
        {
            var (removed, total) = section is null ? (0, 0) : DeletedShare(section, changes);
            if (changes.Count > 0 && total > 0 && (double)removed / total > request.MaxDeletionShare)
            {
                throw new CollabRequestException(CollabErrorKind.Conflict, 409,
                    $"The patch would remove {removed} of the section's {total} words; nothing was applied.", reason: CollabRequestException.LargeDeletionReason);
            }
            deletion = new CollabDeletion(removed, total);
        }
        foreach (var (id, left) in kept)
        {
            if (left.Count == 0)
                doc.Pending.Remove(id);
            else
                doc.Pending[id] = left;
        }

        CollabVersionPair? versions = null;
        if (request.Mode == CollabPatchMode.Direct)
        {
            if (changes.Count > 0)
            {
                var before = new CollabVersionRef(Guid.NewGuid(), ++_versions);
                Apply(section!, changes);
                versions = new CollabVersionPair(before, new CollabVersionRef(Guid.NewGuid(), ++_versions));
                doc.VersionsBySuggestion[request.SuggestionId] = versions;
            }
        }
        else if (changes.Count > 0)
            doc.Pending[request.SuggestionId] = changes;

        Store(documentId);
        // One list per edit (C3): the target of a replace or delete, the block an insert added; none for a conflict.
        var editBlocks = request.Edits.Select((edit, i) => applied.Contains(i)
            ? (IReadOnlyList<string>)[changes[applied.IndexOf(i)].Op is "insert_after" or "insert_before" ? changes[applied.IndexOf(i)].NewId : edit.Block]
            : []).ToList();
        var result = new CollabPatchResult(applied, conflicts, ProjectionOf(documentId), versions, superseded, editBlocks) { Deletion = deletion };
        _applied[request.SuggestionId] = result;
        if (AppliedChanges is not null)
            AppliedChanges[request.SuggestionId] = request.Mode == CollabPatchMode.Direct ? "direct" : "suggest";
        if (AppliedButUnstoredNext)
        {
            AppliedButUnstoredNext = false;
            throw new CollabUnavailableException("The collab service answered 503.");
        }
        if (AnswerLostNext is { } lost)
        {
            AnswerLostNext = null;
            throw lost;
        }
        return Task.FromResult(result);
    }

    public Task<CollabResolveResult> ResolveSuggestionAsync(Guid documentId, Guid suggestionId, CollabResolveRequest request, CancellationToken cancellationToken = default)
    {
        Record("Resolve", $"resolve {documentId} {suggestionId} {request.Action} [{string.Join(",", request.Blocks ?? [])}]");
        if (request.Blocks is not { Count: > 0 })
            throw new CollabRequestException(CollabErrorKind.InvalidRequest, 400, "blocks must be a non-empty array of block IDs.");
        RequireChangeable(documentId);
        var doc = _docs[documentId];
        if (!doc.Pending.TryGetValue(suggestionId, out var changes))
            return Task.FromResult(new CollabResolveResult([], ProjectionOf(documentId), null, []));

        var chosen = changes.Where(c => request.Blocks.Contains(c.Op is "insert_after" or "insert_before" ? c.NewId : c.Anchor)).ToList();
        var before = doc.Copy();
        CollabVersionPair? versions = null;
        if (request.Action == CollabResolveAction.Accept && chosen.Count > 0)
        {
            var section = doc.Entries.OfType<Section>().FirstOrDefault(s => s.Blocks.Any(b => chosen.Any(c => c.Anchor == b.Id)));
            versions = new CollabVersionPair(new CollabVersionRef(Guid.NewGuid(), ++_versions), new CollabVersionRef(Guid.NewGuid(), ++_versions));
            if (section is not null)
                Apply(section, chosen);
            else
                ApplyTopLevel(doc, chosen);
        }
        var remaining = changes.Except(chosen).ToList();
        if (remaining.Count == 0)
            doc.Pending.Remove(suggestionId);
        else
            doc.Pending[suggestionId] = remaining;
        Store(documentId);
        if (chosen.Count > 0)
            _undo[suggestionId] = (request.UserId, before, ProjectionOf(documentId).StateHash);
        return Task.FromResult(new CollabResolveResult(BlocksOf(remaining), ProjectionOf(documentId), versions, BlocksOf(chosen)));
    }

    /// <summary>The last resolve of the suggestion as a whole, while nothing in the document changed since.</summary>
    public Task<CollabUndoResult> UndoSuggestionAsync(
        Guid documentId, Guid suggestionId, IReadOnlyList<string> blocks, Guid userId, CancellationToken cancellationToken = default)
    {
        Record("Undo", $"undo {documentId} {suggestionId} [{string.Join(",", blocks)}]");
        RequireChangeable(documentId);
        if (!_undo.Remove(suggestionId, out var undo) || undo.UserId != userId || undo.After != ProjectionOf(documentId).StateHash)
            throw new CollabRequestException(CollabErrorKind.Conflict, 409, "Too late.", reason: CollabRequestException.TooLateReason);
        var held = _docs[documentId].Pending.GetValueOrDefault(suggestionId) ?? [];
        _docs[documentId] = undo.Before;
        Store(documentId);
        return Task.FromResult(new CollabUndoResult(BlocksOf(undo.Before.Pending[suggestionId].Except(held)), ProjectionOf(documentId)));
    }

    public Task<Projection> AddLiveSectionAsync(Guid documentId, CollabLiveSectionRequest request, CancellationToken cancellationToken = default)
    {
        Record("AddLiveSection", $"live-section {documentId} {request.SectionId}" + (request.WrapBlocks is null ? "" : $" wrap {request.WrapBlocks.Count}"));
        RequireChangeable(documentId);
        var doc = _docs[documentId];
        var section = new Section(request.SectionId, Id());
        if (request.WrapBlocks is { Count: > 0 } wrap)
        {
            var indexes = wrap.Select(id => doc.Entries.FindIndex(e => e is Block b && b.Id == id)).ToList();
            if (indexes.Any(i => i < 0))
                throw new CollabRequestException(CollabErrorKind.Conflict, 409, "A block to wrap is not a top-level block outside a live section.");
            indexes.Sort();
            if (indexes.Where((index, k) => k > 0 && index != indexes[k - 1] + 1).Any())
                throw new CollabRequestException(CollabErrorKind.InvalidRequest, 422, "The blocks to wrap must be adjacent, each once.");
            section.Blocks.AddRange(indexes.Select(i => (Block)doc.Entries[i]));
            doc.Entries.RemoveRange(indexes[0], indexes.Count);
            doc.Entries.Insert(indexes[0], section);
        }
        else
        {
            section.Blocks.Add(new Block(Id(), request.Markdown ?? ""));
            var at = doc.Entries.Count;
            if (request.AfterBlock is { } after)
            {
                at = doc.Entries.FindIndex(e => e is Block b && b.Id == after || e is Section s && s.Blocks.Any(b => b.Id == after));
                if (at < 0)
                    throw new CollabRequestException(CollabErrorKind.Conflict, 409, $"Block {after} does not exist.");
                at++;
            }
            doc.Entries.Insert(at, section);
        }
        Store(documentId);
        return Task.FromResult(ProjectionOf(documentId));
    }

    public Task<Projection> RemoveLiveSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default)
    {
        Record("RemoveLiveSection", $"remove-live-section {documentId} {sectionId}");
        RequireChangeable(documentId);
        var doc = _docs[documentId];
        var index = doc.Entries.FindIndex(e => e is Section s && s.SectionId == sectionId);
        if (index < 0)
            throw new CollabRequestException(CollabErrorKind.NotFound, 404, "The document has no such live section.");
        var section = (Section)doc.Entries[index];
        doc.Entries.RemoveAt(index);
        doc.Entries.InsertRange(index, section.Blocks);
        Store(documentId);
        return Task.FromResult(ProjectionOf(documentId));
    }

    public Task<int> SetValuesAsync(Guid documentId, IReadOnlyDictionary<Guid, string> values, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<CollabVersionRef> NameVersionAsync(Guid documentId, string name, Guid userId, CancellationToken cancellationToken = default)
    {
        Record("NameVersion", $"version {documentId} {name}");
        return Task.FromResult(new CollabVersionRef(Guid.NewGuid(), ++_versions));
    }

    public Task<CollabVersionRef> MakeReportAsync(Guid documentId, string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<CollabRestoreResult> RestoreAsync(Guid documentId, Guid versionId, Guid userId, CancellationToken cancellationToken = default)
    {
        Record("Restore", $"restore {documentId} {versionId}");
        return Task.FromResult(new CollabRestoreResult(new CollabVersionRef(Guid.NewGuid(), ++_versions), ProjectionOf(documentId)));
    }

    public Task<CollabFile> ExportAsync(Guid documentId, CollabFormat format, string? fileUrl = null, CancellationToken cancellationToken = default)
    {
        Record("Export", $"export {documentId} {format}");
        return Task.FromResult(new CollabFile(Encoding.UTF8.GetBytes(string.Join("\n\n", AllBlocks(_docs[documentId]).Select(b => b.Markdown))), "text/markdown", null));
    }

    public Task<JsonElement> ImportAsync(CollabFormat format, string content, CancellationToken cancellationToken = default)
    {
        Record("Import", $"import {format}");
        return Task.FromResult(JsonDocument.Parse("""{"type":"doc","content":[{"type":"paragraph"}]}""").RootElement);
    }

    public Task DisconnectAsync(Guid documentId, Guid? userId = null, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        Record("Disconnect", $"disconnect {documentId}");
        return Task.CompletedTask;
    }

    public Task DisconnectWorkspaceUserAsync(Guid workspaceId, Guid userId, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default)
    {
        Record("DisconnectWorkspaceUser", $"disconnect-user {workspaceId} {userId}");
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record("DeleteDocument", $"delete {documentId}");
        _docs.Remove(documentId);
        return Task.CompletedTask;
    }

    // ---- Access changes and public pages (CONTRACTS C7, C16.7, C21) ----

    public Task DisconnectUsersAsync(Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset issuedBefore, CancellationToken cancellationToken = default)
    {
        Record("DisconnectUsers", $"disconnect-users {documentId} {userIds.Count}");
        return Task.CompletedTask;
    }

    public Task<CollabRender> RenderPublicAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Record("RenderPublic", $"render {documentId}");
        return Task.FromResult(new CollabRender(JsonDocument.Parse("""{"type":"doc","content":[]}""").RootElement, "render"));
    }

    // ---- Comment marks and person suggestions (CONTRACTS C19.3, C20.3) ----

    /// <summary>The person suggestions registered, in order.</summary>
    public List<(Guid DocumentId, Guid SuggestionId, Guid UserId)> Registered { get; } = [];

    /// <summary>
    /// Marks a range as C19.3 says: a block that is gone, or text there that isn't the quote, is 409 <c>anchor-moved</c>;
    /// an end before the start is 400; more than 50 blocks is 413. A block's text is its Markdown without heading marks,
    /// and a range over several blocks joins them with line breaks. Re-adding a thread whose marks are there changes
    /// nothing.
    /// </summary>
    public Task<CollabCommentResult> AddCommentAsync(Guid documentId, CollabCommentAnchor anchor, CancellationToken cancellationToken = default)
    {
        Record("AddComment", $"comment-add {documentId} {anchor.ThreadId}");
        RequireChangeable(documentId);
        var doc = _docs[documentId];
        if (doc.Threads.TryGetValue(anchor.ThreadId, out var marked))
            return Task.FromResult(new CollabCommentResult(marked.Blocks, marked.Quote, ProjectionOf(documentId)));
        var blocks = AllBlocks(doc).ToList();
        var start = blocks.FindIndex(b => b.Id == anchor.Start.Block);
        var end = blocks.FindIndex(b => b.Id == anchor.End.Block);
        if (start < 0 || end < 0)
            throw new CollabRequestException(CollabErrorKind.Conflict, 409, "A block of the range is gone.", reason: CollabRequestException.AnchorMovedReason);
        if (end < start || (end == start && anchor.End.Offset < anchor.Start.Offset))
            throw new CollabRequestException(CollabErrorKind.InvalidRequest, 400, "The range ends before it starts.");
        if (end - start + 1 > 50)
            throw new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "A comment covers at most 50 blocks.");
        var range = blocks.GetRange(start, end - start + 1);
        var texts = range.Select(b => b.Markdown.TrimStart('#', ' ').Trim()).ToList();
        if (anchor.Start.Offset > texts[0].Length || anchor.End.Offset > texts[^1].Length)
            throw new CollabRequestException(CollabErrorKind.Conflict, 409, "The text changed.", reason: CollabRequestException.AnchorMovedReason);
        var text = range.Count == 1
            ? texts[0][anchor.Start.Offset..anchor.End.Offset]
            : string.Join("\n", new[] { texts[0][anchor.Start.Offset..] }.Concat(texts.Skip(1).Take(texts.Count - 2)).Append(texts[^1][..anchor.End.Offset]));
        if (text != anchor.Quote)
            throw new CollabRequestException(CollabErrorKind.Conflict, 409, "The text changed.", reason: CollabRequestException.AnchorMovedReason);
        doc.Threads[anchor.ThreadId] = (range.Select(b => b.Id).ToList(), text);
        Store(documentId);
        return Task.FromResult(new CollabCommentResult(doc.Threads[anchor.ThreadId].Blocks, text, ProjectionOf(documentId)));
    }

    public Task<Projection> RemoveCommentAsync(Guid documentId, Guid threadId, CancellationToken cancellationToken = default)
    {
        Record("RemoveComment", $"comment-remove {documentId} {threadId}");
        RequireChangeable(documentId);
        _docs[documentId].Threads.Remove(threadId);
        Store(documentId);
        return Task.FromResult(ProjectionOf(documentId));
    }

    public Task RegisterSuggestionAsync(Guid documentId, Guid suggestionId, Guid userId, CancellationToken cancellationToken = default)
    {
        Record("RegisterSuggestion", $"register {documentId} {suggestionId} {userId}");
        RequireChangeable(documentId);
        Registered.Add((documentId, suggestionId, userId));
        return Task.CompletedTask;
    }

    // ---- DOCX import and export (CONTRACTS C7, C24) ----

    public Task<CollabDocxImport> ImportDocxAsync(byte[] content, CancellationToken cancellationToken = default)
    {
        Record("ImportDocx", "import Docx");
        return Task.FromResult(new CollabDocxImport(JsonDocument.Parse("""{"type":"doc","content":[{"type":"paragraph"}]}""").RootElement, [], []));
    }

    public Task<byte[]> ExportDocxAsync(Guid documentId, IReadOnlyDictionary<Guid, CollabExportImage> images, CancellationToken cancellationToken = default)
    {
        Record("ExportDocx", $"export {documentId} Docx");
        // Not a real Word file: the blocks' Markdown after a ZIP signature, for tests that only look at what came back.
        return Task.FromResult(Encoding.UTF8.GetBytes("PK\u0003\u0004" + string.Join("\n\n", AllBlocks(_docs[documentId]).Select(b => b.Markdown))));
    }

    public Task<CollabSectionRender> RenderSectionAsync(Guid documentId, CollabRenderView view, Guid sectionId, CancellationToken cancellationToken = default)
    {
        Record("RenderSection", $"render {documentId} {view} {sectionId}");
        throw new CollabRequestException(CollabErrorKind.SectionNotFound, 404, "The document has no live section with this ID.");
    }

    public Task<CollabFile> ExportWithEmbedsAsync(Guid documentId, CollabExportRequest request, CancellationToken cancellationToken = default)
    {
        Record("ExportWithEmbeds", $"export {documentId} {request.Format}");
        return Task.FromResult(new CollabFile([], "application/octet-stream", null));
    }

    /// <summary>People delete all the text a thread's marks were on; with <paramref name="blocks"/>, undo brings them back there.</summary>
    public void SetThreadPresent(Guid documentId, Guid threadId, IReadOnlyList<string>? blocks)
    {
        var doc = _docs[documentId];
        if (blocks is not null)
            doc.Threads[threadId] = (blocks.ToList(), "");
        else
            doc.Threads.Remove(threadId);
        Store(documentId);
    }

    /// <summary>The <c>threads</c> of the document's projection as the collab service would store them (C19.2).</summary>
    public StoredThreads? StoredThreadsOf(Guid documentId) =>
        _docs.TryGetValue(documentId, out var doc)
            ? new StoredThreads(Documents?.Projections.GetValueOrDefault(documentId).UpdatedAt ?? Time.GetUtcNow().UtcDateTime,
                doc.Threads.Select(t => new ProjectionThread(t.Key, t.Value.Blocks, t.Value.Quote)).ToList())
            : null;

    /// <summary>
    /// A person types in suggesting mode, under their suggestion's ID (sanctioned by the collab service, C20.3):
    /// <c>replace</c> marks text inside <paramref name="blockId"/>; <c>insert_after</c> adds a new pending block after it
    /// (its id is returned).
    /// </summary>
    public string SuggestAsPerson(Guid documentId, Guid suggestionId, string op, string blockId, string markdown)
    {
        var doc = _docs[documentId];
        if (!doc.Pending.TryGetValue(suggestionId, out var changes))
            doc.Pending[suggestionId] = changes = [];
        var change = new Change(op, blockId, markdown, Id());
        changes.Add(change);
        Store(documentId);
        return op is "insert_after" or "insert_before" ? change.NewId : blockId;
    }

    /// <summary>The top-level blocks (outside live sections) holding <paramref name="text"/>.</summary>
    public string BlockWith(Guid documentId, string text) =>
        AllBlocks(_docs[documentId]).First(b => b.Markdown.Contains(text, StringComparison.Ordinal)).Id;

    // ---- Document scope (CONTRACTS C3, C7) ----

    /// <summary>
    /// A patch with <c>sectionId: null</c>: edits on the top-level blocks outside live sections. Inserting next to a
    /// section's node is allowed; replacing or deleting it is <c>section-node</c>, a block inside a section
    /// <c>outside-section</c>. A direct patch is measured over the words outside live sections (C25.3's document scope)
    /// and refused past <c>maxDeletionShare</c>, as in a section.
    /// </summary>
    private CollabPatchResult DocumentPatch(Guid documentId, Doc doc, CollabPatchRequest request)
    {
        var others = doc.Pending.Values.ToList();
        var applied = new List<int>();
        var conflicts = new List<CollabPatchConflict>();
        var changes = new List<Change>();
        var touched = new HashSet<string>();
        for (var i = 0; i < request.Edits.Count; i++)
        {
            var edit = request.Edits[i];
            var block = doc.Entries.OfType<Block>().FirstOrDefault(b => b.Id == edit.Block);
            var node = doc.Entries.OfType<Section>().FirstOrDefault(s => s.NodeId == edit.Block);
            string? reason = null;
            if (node is not null)
                reason = edit.NeedsBaseHash ? CollabConflictReasons.SectionNode : null;
            else if (block is null)
                reason = Find(doc, edit.Block) is null ? CollabConflictReasons.MissingBlock : CollabConflictReasons.OutsideSection;
            else if (edit.NeedsBaseHash && others.Any(p => p.Any(c => c.Op is "replace" or "delete" && c.Anchor == block.Id)))
                reason = CollabConflictReasons.PendingSuggestion;
            else if (edit.NeedsBaseHash && (edit.BaseHash != Hash(block.Markdown) || !touched.Add(block.Id)))
                reason = CollabConflictReasons.HashMismatch;
            if (reason is not null)
            {
                conflicts.Add(new CollabPatchConflict(i, reason));
                continue;
            }
            applied.Add(i);
            changes.Add(new Change(edit.Op, edit.Block, edit.Markdown, Id()));
        }

        CollabVersionPair? versions = null;
        CollabDeletion? deletion = null;
        if (request.Mode == CollabPatchMode.Direct)
        {
            var before = TopLevelWords(doc);
            var after = new Doc();
            after.Entries.AddRange(doc.Entries.Select(e => e is Block b ? new Block(b.Id, b.Markdown) : e));
            ApplyTopLevel(after, changes);
            var kept = TopLevelWords(after).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
            var removed = 0;
            foreach (var word in before)
            {
                if (kept.TryGetValue(word, out var n) && n > 0)
                    kept[word] = n - 1;
                else
                    removed++;
            }
            if (changes.Count > 0 && before.Count > 0 && (double)removed / before.Count > request.MaxDeletionShare)
                throw new CollabRequestException(CollabErrorKind.Conflict, 409,
                    $"The patch would remove {removed} of the document's {before.Count} words; nothing was applied.", reason: CollabRequestException.LargeDeletionReason);
            deletion = new CollabDeletion(removed, before.Count);
            if (changes.Count > 0)
            {
                var first = new CollabVersionRef(Guid.NewGuid(), ++_versions);
                ApplyTopLevel(doc, changes);
                versions = new CollabVersionPair(first, new CollabVersionRef(Guid.NewGuid(), ++_versions));
                doc.VersionsBySuggestion[request.SuggestionId] = versions;
            }
        }
        else if (changes.Count > 0)
            doc.Pending[request.SuggestionId] = changes;

        Store(documentId);
        var editBlocks = request.Edits.Select((edit, i) => applied.Contains(i)
            ? (IReadOnlyList<string>)[changes[applied.IndexOf(i)].Op is "insert_after" or "insert_before" ? changes[applied.IndexOf(i)].NewId : edit.Block]
            : []).ToList();
        var result = new CollabPatchResult(applied, conflicts, ProjectionOf(documentId), versions, [], editBlocks) { Deletion = deletion };
        _applied[request.SuggestionId] = result;
        if (AppliedChanges is not null)
            AppliedChanges[request.SuggestionId] = request.Mode == CollabPatchMode.Direct ? "direct" : "suggest";
        if (AppliedButUnstoredNext)
        {
            AppliedButUnstoredNext = false;
            throw new CollabUnavailableException("The collab service answered 503.");
        }
        if (AnswerLostNext is { } lost)
        {
            AnswerLostNext = null;
            throw lost;
        }
        return result;
    }

    /// <summary>The words of the top-level blocks outside live sections, as a section's are counted.</summary>
    private static List<string> TopLevelWords(Doc doc) =>
        doc.Entries.OfType<Block>().Where(b => !SectionLayout.IsPlaceholder(new SectionBlock(b.Id, TypeOf(b.Markdown), b.Markdown, b.Markdown, "")))
            .SelectMany(b => Word().Matches(TextNormalization.Normalize(VisibleText.Of(b.Markdown))).Select(m => m.Value.ToLowerInvariant()))
            .ToList();

    // ---- the model ----

    public Projection ProjectionOf(Guid documentId)
    {
        var doc = _docs[documentId];
        var blocks = new List<ProjectionBlock>();
        var sections = new List<ProjectionSection>();
        var pendingAt = doc.Pending.SelectMany(p => p.Value.Where(c => c.Op is "replace" or "delete").Select(c => (c.Anchor, p.Key)))
            .ToLookup(x => x.Anchor, x => x.Key);
        foreach (var entry in doc.Entries)
        {
            if (entry is Block block)
                blocks.Add(View(block, null, pendingAt));
            else if (entry is Section section)
            {
                blocks.AddRange(section.Blocks.Select(b => View(b, section.SectionId, pendingAt)));
                sections.Add(new ProjectionSection(section.SectionId, section.NodeId, section.Blocks.Select(b => b.Id).ToList()));
            }
        }
        var outline = blocks.Where(b => b.Type == "heading").Select(b => new ProjectionOutlineItem(b.Id, 2, b.Text)).ToList();
        var suggestions = doc.Pending.Select(p => new ProjectionSuggestion(p.Key, BlocksOf(p.Value))).ToList();
        var duplicates = sections.GroupBy(s => s.SectionId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        return new Projection(1, Hash(string.Join("|", blocks.Select(b => b.Hash))), outline, sections, blocks, suggestions, duplicates,
            blocks.Sum(b => b.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length))
        {
            Embeds = blocks.Where(b => b.EmbedSectionId is not null).Select(b => new ProjectionEmbed(b.Id, b.EmbedSectionId!.Value)).ToList()
        };
    }

    // A top-level line <!-- arxtic:embed <id> --> is an embedded section (C42.1): no text, and its section's ID.
    private static ProjectionBlock View(Block block, Guid? sectionId, ILookup<string, Guid> pendingAt)
    {
        var type = TypeOf(block.Markdown);
        var embed = type == ProjectionBlock.EmbedType && sectionId is null && Guid.TryParse(block.Markdown.Trim()[18..^4], out var embedded) ? embedded : (Guid?)null;
        return new ProjectionBlock(block.Id, type, sectionId, embed is null ? block.Markdown.TrimStart('#', ' ').Trim() : "", block.Markdown, Hash(block.Markdown),
            pendingAt[block.Id].Distinct().ToList()) { EmbedSectionId = embed };
    }

    /// <summary>
    /// How many of the section's words direct <paramref name="changes"/> would remove, of how many (C7 <c>large-deletion</c>):
    /// placeholder paragraphs left out, words compared as a multiset.
    /// </summary>
    private static (int Removed, int Total) DeletedShare(Section section, IReadOnlyList<Change> changes)
    {
        var after = new Section(section.SectionId, section.NodeId);
        after.Blocks.AddRange(section.Blocks.Select(b => new Block(b.Id, b.Markdown)));
        Apply(after, changes);
        var kept = WordsOf(after).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var old = WordsOf(section);
        var removed = 0;
        foreach (var word in old)
        {
            if (kept.TryGetValue(word, out var n) && n > 0)
                kept[word] = n - 1;
            else
                removed++;
        }
        return (removed, old.Count);
    }

    private static List<string> WordsOf(Section section) =>
        section.Blocks.Where(b => !SectionLayout.IsPlaceholder(new SectionBlock(b.Id, TypeOf(b.Markdown), b.Markdown, b.Markdown, "")))
            .SelectMany(b => Word().Matches(TextNormalization.Normalize(VisibleText.Of(b.Markdown))).Select(m => m.Value.ToLowerInvariant()))
            .ToList();

    private static List<string> BlocksOf(IEnumerable<Change> changes) =>
        changes.Select(c => c.Op is "insert_after" or "insert_before" ? c.NewId : c.Anchor).Distinct().ToList();

    private static void Apply(Section section, IReadOnlyList<Change> changes)
    {
        foreach (var change in changes)
        {
            var index = section.Blocks.FindIndex(b => b.Id == change.Anchor);
            if (index < 0)
                continue;
            switch (change.Op)
            {
                case "replace":
                    section.Blocks[index].Markdown = change.Markdown ?? "";
                    break;
                case "delete":
                    section.Blocks.RemoveAt(index);
                    break;
                case "insert_after":
                    section.Blocks.Insert(index + 1, new Block(change.NewId, change.Markdown ?? ""));
                    break;
                case "insert_before":
                    section.Blocks.Insert(index, new Block(change.NewId, change.Markdown ?? ""));
                    break;
            }
        }
    }

    private static void ApplyTopLevel(Doc doc, IReadOnlyList<Change> changes)
    {
        foreach (var change in changes)
        {
            // A block, or (document scope) a live section's node to insert next to.
            var index = doc.Entries.FindIndex(e => e is Block b && b.Id == change.Anchor || e is Section s && s.NodeId == change.Anchor);
            if (index < 0 || (doc.Entries[index] is Section && change.Op is "replace" or "delete"))
                continue;
            switch (change.Op)
            {
                case "replace":
                    ((Block)doc.Entries[index]).Markdown = change.Markdown ?? "";
                    break;
                case "delete":
                    doc.Entries.RemoveAt(index);
                    break;
                case "insert_after":
                    doc.Entries.Insert(index + 1, new Block(change.NewId, change.Markdown ?? ""));
                    break;
                case "insert_before":
                    doc.Entries.Insert(index, new Block(change.NewId, change.Markdown ?? ""));
                    break;
            }
        }
    }

    private void RequireChangeable(Guid documentId)
    {
        if (!_docs.ContainsKey(documentId))
            throw new CollabRequestException(CollabErrorKind.NotFound, 404, "No such document.");
        if (Documents?.Documents.FirstOrDefault(d => d.Id == documentId) is { IsTrashed: true })
            throw new CollabRequestException(CollabErrorKind.Conflict, 409, "The document is in the trash.");
    }

    private void Store(Guid documentId)
    {
        if (Documents is null)
            return;
        Documents.Projections[documentId] = (ProjectionOf(documentId), Time.GetUtcNow().UtcDateTime);
    }

    private void Record(string method, string call)
    {
        if (FailNext.Remove(method, out var failure) || FailAlways.TryGetValue(method, out failure))
            throw failure;
        Calls.Add(call);
    }

    private static IEnumerable<Block> AllBlocks(Doc doc) =>
        doc.Entries.SelectMany(e => e is Section s ? s.Blocks : [(Block)e]);

    private static Block? Find(Doc doc, string id) => AllBlocks(doc).FirstOrDefault(b => b.Id == id);

    private static string TypeOf(string markdown) => markdown.TrimStart() switch
    {
        var m when m.StartsWith("<!-- arxtic:embed ", StringComparison.Ordinal) && m.TrimEnd().EndsWith(" -->", StringComparison.Ordinal) => ProjectionBlock.EmbedType,
        var m when m.StartsWith('#') => "heading",
        var m when m.StartsWith('|') => "table",
        var m when m.StartsWith("- ", StringComparison.Ordinal) => "bulletList",
        _ => "paragraph"
    };

    private static string Id() => Guid.NewGuid().ToString();

    private sealed class Doc
    {
        public List<object> Entries { get; } = [];
        public List<Section> Removed { get; } = [];
        public Dictionary<Guid, List<Change>> Pending { get; } = [];
        public Dictionary<Guid, CollabVersionPair> VersionsBySuggestion { get; } = [];
        public Dictionary<Guid, (List<string> Blocks, string Quote)> Threads { get; } = [];

        public Doc Copy()
        {
            var copy = new Doc();
            foreach (var entry in Entries)
            {
                if (entry is Section section)
                {
                    var same = new Section(section.SectionId, section.NodeId);
                    same.Blocks.AddRange(section.Blocks.Select(b => new Block(b.Id, b.Markdown)));
                    copy.Entries.Add(same);
                }
                else
                    copy.Entries.Add(new Block(((Block)entry).Id, ((Block)entry).Markdown));
            }
            copy.Removed.AddRange(Removed);
            foreach (var (id, changes) in Pending)
                copy.Pending[id] = [.. changes];
            foreach (var (id, versions) in VersionsBySuggestion)
                copy.VersionsBySuggestion[id] = versions;
            foreach (var (id, thread) in Threads)
                copy.Threads[id] = thread;
            return copy;
        }
    }

    private sealed class Block(string id, string markdown)
    {
        public string Id { get; } = id;
        public string Markdown { get; set; } = markdown;
    }

    private sealed class Section(Guid sectionId, string nodeId)
    {
        public Guid SectionId { get; } = sectionId;
        public string NodeId { get; } = nodeId;
        public List<Block> Blocks { get; } = [];
    }

    private sealed record Change(string Op, string Anchor, string? Markdown, string NewId);

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
