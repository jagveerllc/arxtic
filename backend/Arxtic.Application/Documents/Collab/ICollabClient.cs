using Jagveer.Platform.Contracts.Problems;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Domain.Documents;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// The collab service's internal API (CONTRACTS C7). Server-side changes go through it, so they reach connected
/// editors at once and work on documents nobody has open.
/// </summary>
/// <exception cref="CollabUnavailableException">Every method: not configured, unreachable, timed out, 5xx, or the
/// internal secret was refused.</exception>
/// <exception cref="CollabRequestException">Every method: the service answered not-found, invalid-request or
/// conflict.</exception>
public interface ICollabClient
{
    /// <summary>
    /// Creates the document's state and version 1 from <paramref name="content"/> (or an empty paragraph when null).
    /// The <c>documents</c> row must exist first.
    /// </summary>
    Task<Projection> CreateDocumentAsync(Guid documentId, CollabContent? content, CollabCreateReason reason, CancellationToken cancellationToken = default);

    /// <summary>The current projection, from the live in-memory state when the document is loaded.</summary>
    Task<Projection> GetProjectionAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>Applies a live section's edits as a suggestion, or directly.</summary>
    /// <exception cref="ArgumentException">The request fails <see cref="CollabPatchRequest.EnsureValid"/>; nothing is sent.</exception>
    Task<CollabPatchResult> PatchAsync(Guid documentId, CollabPatchRequest request, CancellationToken cancellationToken = default);

    /// <summary>Accepts or rejects a suggestion, or some of its blocks.</summary>
    Task<CollabResolveResult> ResolveSuggestionAsync(
        Guid documentId, Guid suggestionId, CollabResolveRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes back what <paramref name="userId"/> last accepted or rejected in these blocks (C7). A conflict
    /// (<see cref="CollabRequestException.IsTooLate"/>) when that is too long ago or the text changed since.
    /// </summary>
    Task<CollabUndoResult> UndoSuggestionAsync(
        Guid documentId, Guid suggestionId, IReadOnlyList<string> blocks, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Wraps blocks in a live section, or inserts a new one.</summary>
    Task<Projection> AddLiveSectionAsync(Guid documentId, CollabLiveSectionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unwraps a live section, keeping its content in place. Not found (<see cref="CollabErrorKind.NotFound"/>) when
    /// the document has no section with this id.
    /// </summary>
    Task<Projection> RemoveLiveSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes what each section says into the document's live values of it (CONTRACTS C42.8), those inside its own live
    /// sections aside. Returns how many it changed.
    /// </summary>
    Task<int> SetValuesAsync(Guid documentId, IReadOnlyDictionary<Guid, string> values, CancellationToken cancellationToken = default);

    /// <summary>Records a named version of the current state.</summary>
    Task<CollabVersionRef> NameVersionAsync(Guid documentId, string name, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the current state as a weekly report (CONTRACTS C12.4), with where the document changed since the last one
    /// as its summary.
    /// </summary>
    Task<CollabVersionRef> MakeReportAsync(Guid documentId, string name, CancellationToken cancellationToken = default);

    /// <summary>Writes an old version's content as a new change, recording a Restore version.</summary>
    Task<CollabRestoreResult> RestoreAsync(Guid documentId, Guid versionId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The document as Markdown or HTML. For HTML, <paramref name="fileUrl"/> is the template for images' <c>src</c>:
    /// a relative or http(s) URL holding <c>{id}</c>, which the collab service replaces with each file's ID.
    /// </summary>
    Task<CollabFile> ExportAsync(Guid documentId, CollabFormat format, string? fileUrl = null, CancellationToken cancellationToken = default);

    /// <summary>Converts Markdown or HTML to the document schema's JSON.</summary>
    Task<JsonElement> ImportAsync(CollabFormat format, string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the document's connections (one user's, or everyone's) after an access change, and refuses their
    /// collab tokens issued before <paramref name="issuedBefore"/>: when the change was made, on this server's clock
    /// (CONTRACTS C7). Without it, the collab service uses its own clock, in whole seconds.
    /// </summary>
    Task DisconnectAsync(Guid documentId, Guid? userId = null, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default);

    /// <summary>Closes connections and unloads the document. The API deletes the rows itself.</summary>
    Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes <paramref name="userId"/>'s connections to every document of the workspace and refuses their collab
    /// tokens issued before <paramref name="issuedBefore"/> (matched by <c>ws</c> and <c>sub</c>), after they lost
    /// access or edit rights there.
    /// </summary>
    Task DisconnectWorkspaceUserAsync(Guid workspaceId, Guid userId, DateTimeOffset? issuedBefore = null, CancellationToken cancellationToken = default);

    // ---- Access changes and public pages (CONTRACTS C7, C16.7, C21) ----

    /// <summary>
    /// Closes these users' connections to the document, on <c>doc:</c> and <c>view:</c> alike, and refuses their
    /// collab tokens issued before <paramref name="issuedBefore"/> (C16.7: a link revoked, rotated, lowered or
    /// expired). Callers send at most <see cref="MaxDisconnectUsers"/>; past that, a document-wide
    /// <see cref="DisconnectAsync"/>.
    /// </summary>
    Task DisconnectUsersAsync(Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset issuedBefore, CancellationToken cancellationToken = default);

    /// <summary>The most users one <see cref="DisconnectUsersAsync"/> names.</summary>
    const int MaxDisconnectUsers = 1000;

    /// <summary>
    /// The document's public render (C21): doc-core's <c>publicView</c> of the live document when it's loaded, else
    /// of the stored state, and its <c>renderHash</c>, which pending suggestions don't change.
    /// </summary>
    /// <exception cref="CollabRequestException">Not found, or (413) a render over 8 MiB.</exception>
    Task<CollabRender> RenderPublicAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The whole document's reader view (C18): doc-core's <c>readerView</c> (the accepted view without comment marks) of
    /// the live document when it's loaded, else of the stored state, and its <c>renderHash</c>. What a duplicate copies
    /// (C12).
    /// </summary>
    /// <exception cref="CollabRequestException">Not found, or (413) a render over 8 MiB.</exception>
    Task<CollabRender> RenderReaderAsync(Guid documentId, CancellationToken cancellationToken = default);

    // ---- Comment marks and person suggestions (CONTRACTS C19.3, C20.3) ----

    /// <summary>
    /// Marks <paramref name="anchor"/>'s range with the thread's comment mark, as one server change, and registers the
    /// thread (C20.3). Adding a registered thread whose marks are there changes nothing, so a retry after a 503 is safe.
    /// </summary>
    /// <exception cref="CollabRequestException">409 <c>conflict</c> with reason <c>anchor-moved</c>
    /// (<see cref="CollabRequestException.IsAnchorMoved"/>) when the text there no longer matches the quote or a block
    /// is gone; 400 for a malformed point or an end before the start; 413 for more than 50 blocks or 10,000 units; 409
    /// for a trashed document or one over its size caps.</exception>
    Task<CollabCommentResult> AddCommentAsync(Guid documentId, CollabCommentAnchor anchor, CancellationToken cancellationToken = default);

    /// <summary>Removes every mark of the thread. Idempotent.</summary>
    Task<Projection> RemoveCommentAsync(Guid documentId, Guid threadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers a person's suggestion (C20.3), so marks with its ID that <paramref name="userId"/>'s connection writes
    /// are kept. Idempotent.
    /// </summary>
    Task RegisterSuggestionAsync(Guid documentId, Guid suggestionId, Guid userId, CancellationToken cancellationToken = default);

    // ---- DOCX import and export (CONTRACTS C7, C24) ----

    /// <summary>
    /// Converts a DOCX file to the document schema's JSON. Its images come back as <see cref="CollabImportedImage"/>s,
    /// referenced in the JSON by <c>arxtic-import:&lt;n&gt;</c> image <c>fileId</c>s, for the caller to store; and what
    /// was left out (EMF images, for instance) as warnings.
    /// </summary>
    /// <exception cref="CollabRequestException">413 <c>too-large-to-convert</c> past a cap (ZIP structure, images, blocks),
    /// 422 for a file that isn't a usable Word document or ran past the time limit.</exception>
    Task<CollabDocxImport> ImportDocxAsync(byte[] content, CancellationToken cancellationToken = default);

    /// <summary>
    /// The document's accepted view as a DOCX file, with <paramref name="images"/> (the files it shows that the caller
    /// loaded; any other becomes a placeholder).
    /// </summary>
    /// <exception cref="CollabRequestException">Not found, or 413 for a file over 64 MiB.</exception>
    Task<byte[]> ExportDocxAsync(Guid documentId, IReadOnlyDictionary<Guid, CollabExportImage> images, CancellationToken cancellationToken = default);

    // ---- Transclusion (CONTRACTS C42.2, C42.3) ----

    /// <summary>
    /// One live section's children in the document's reader or public view (C42.2), and their <c>renderHash</c>: what an
    /// embed of the section shows. Never the whole document, a suggestion, a comment or their IDs.
    /// </summary>
    /// <exception cref="CollabRequestException"><see cref="CollabErrorKind.SectionNotFound"/> when the view has no attached
    /// node for the section (unknown, detached, or a pending insertion); not found for a document without content; 413
    /// for a render over 8 MiB.</exception>
    Task<CollabSectionRender> RenderSectionAsync(Guid documentId, CollabRenderView view, Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The document exported with its embedded sections (C42.3, <c>POST …/export</c> for every format): each
    /// <c>sectionEmbed</c> becomes the blocks <see cref="CollabExportRequest.Embeds"/> gives for its section, or the
    /// placeholder paragraph when its entry is unavailable or missing. Images inside embedded content use the same
    /// <see cref="CollabExportRequest.Images"/> (docx) or <see cref="CollabExportRequest.FileUrl"/> (html).
    /// </summary>
    /// <exception cref="CollabRequestException">Not found; 422 for embedded content that isn't blocks a section can hold;
    /// 413 past the size or block caps.</exception>
    Task<CollabFile> ExportWithEmbedsAsync(Guid documentId, CollabExportRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Converts one Markdown or HTML file of an archive (C48.2, <c>POST /internal/import</c> with <c>refs: true</c>): the
    /// document JSON, where each relative link and image (and wikilink) is a placeholder <c>arxtic-import:&lt;n&gt;</c>,
    /// and the list of those references for the caller to resolve.
    /// </summary>
    Task<CollabImportWithRefs> ImportWithRefsAsync(CollabFormat format, string content, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This collab client doesn't import archives.");
}

/// <summary>An archive file's document JSON and the relative references in it (C48.2).</summary>
public sealed record CollabImportWithRefs(JsonElement Json, IReadOnlyList<CollabImportRef> Refs);

/// <summary>
/// One reference of an archive file (C48.2): its placeholder (<c>arxtic-import:&lt;n&gt;</c>, a link's <c>href</c> or
/// an image's <c>fileId</c>), whether it is a link or an image, the target as written, and whether it was a wikilink
/// (<c>[[Name]]</c>, a name rather than a path).
/// </summary>
public sealed record CollabImportRef(string Ref, string Kind, string Target, bool Wiki = false)
{
    public bool IsImage => Kind == "image";
}

/// <summary>
/// The relative paths a Markdown export of an archive writes (C48.3): for each image file ID and each document ID of
/// the archive, its path from the exported file, URL-encoded.
/// </summary>
public sealed record CollabExportPaths(IReadOnlyDictionary<Guid, string> Files, IReadOnlyDictionary<Guid, string> Documents);

/// <summary>Which view a render shows (C42.2): what View access sees, or what a public page shows.</summary>
public enum CollabRenderView
{
    Reader,
    Public
}

/// <summary>A section's render: its children in the view as an array of ProseMirror blocks, and their hash.</summary>
public sealed record CollabSectionRender(JsonElement Content, string RenderHash, string? StateHash = null);

/// <summary>
/// What an export shows for one embedded section (C42.3): its blocks (<see cref="Content"/>, a JSON array), or
/// <see cref="Unavailable"/>: exactly one of the two, as the collab service requires.
/// </summary>
public sealed record CollabEmbedContent
{
    private CollabEmbedContent(JsonElement? content) => Content = content;

    /// <summary>The section's blocks; null when <see cref="Unavailable"/>.</summary>
    public JsonElement? Content { get; }

    public bool Unavailable => Content is null;

    /// <exception cref="ArgumentException"><paramref name="content"/> isn't a JSON array.</exception>
    public static CollabEmbedContent Of(JsonElement content) =>
        content.ValueKind == JsonValueKind.Array
            ? new CollabEmbedContent(content.Clone())
            : throw new RuleException(400, "An embed's content is an array of blocks.");

    public static readonly CollabEmbedContent NotAvailable = new((JsonElement?)null);
}

/// <summary>
/// A <c>POST …/export</c> (C42.3): the format; for docx the <see cref="Images"/> the export embeds; for html the
/// <see cref="FileUrl"/> template for images' <c>src</c>; and each embedded section's content by section ID.
/// </summary>
public sealed record CollabExportRequest(
    CollabFormat Format,
    IReadOnlyDictionary<Guid, CollabEmbedContent> Embeds,
    IReadOnlyDictionary<Guid, CollabExportImage>? Images = null,
    string? FileUrl = null,
    CollabExportPaths? Paths = null);

/// <summary>A converted DOCX file: the document's JSON, its images, and at most 20 warnings.</summary>
public sealed record CollabDocxImport(JsonElement Json, IReadOnlyList<CollabImportedImage> Images, IReadOnlyList<string> Warnings);

/// <summary>An image of a DOCX import, as the document references it (<c>arxtic-import:&lt;n&gt;</c>).</summary>
public sealed record CollabImportedImage(string Ref, string ContentType, byte[] Data);

/// <summary>An image a DOCX export embeds.</summary>
public sealed record CollabExportImage(string ContentType, byte[] Data);

/// <summary>A public render: the document's <c>publicView</c> as ProseMirror JSON, and its hash.</summary>
public sealed record CollabRender(JsonElement Content, string RenderHash, string? StateHash = null);

/// <summary>Initial content: Markdown, or document JSON.</summary>
public sealed record CollabContent
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Markdown { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Json { get; init; }

    public static CollabContent FromMarkdown(string markdown) => new() { Markdown = markdown };

    public static CollabContent FromJson(JsonElement json) => new() { Json = json };
}

[JsonConverter(typeof(JsonStringEnumConverter<CollabCreateReason>))]
public enum CollabCreateReason
{
    Created,
    Import
}

[JsonConverter(typeof(JsonStringEnumConverter<CollabPatchMode>))]
public enum CollabPatchMode
{
    /// <summary>The edits become a pending suggestion.</summary>
    [JsonStringEnumMemberName("suggest")] Suggest,

    /// <summary>The edits are applied, between BeforeAi and AfterAi versions.</summary>
    [JsonStringEnumMemberName("direct")] Direct
}

[JsonConverter(typeof(JsonStringEnumConverter<CollabResolveAction>))]
public enum CollabResolveAction
{
    [JsonStringEnumMemberName("accept")] Accept,
    [JsonStringEnumMemberName("reject")] Reject
}

[JsonConverter(typeof(JsonStringEnumConverter<CollabFormat>))]
public enum CollabFormat
{
    [JsonStringEnumMemberName("md")] Markdown,
    [JsonStringEnumMemberName("html")] Html,

    /// <summary>Word (C24): only through <see cref="ICollabClient.ImportDocxAsync"/> and <see cref="ICollabClient.ExportDocxAsync"/>.</summary>
    [JsonStringEnumMemberName("docx")] Docx
}

/// <summary>
/// One block edit (CONTRACTS C3 <c>PatchEdit</c>): <see cref="Op"/> is one of <see cref="Ops"/>;
/// <see cref="Markdown"/> is required except for <c>delete</c>; <see cref="BaseHash"/>, the <c>blockHash</c> the edit
/// was made against, is required for <c>replace</c> and <c>delete</c> (a block that changed since is a
/// <c>hash-mismatch</c> conflict) and ignored for inserts. Citations stay with the API.
/// </summary>
public sealed record CollabPatchEdit(
    string Op,
    string Block,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Markdown,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseHash = null)
{
    public static readonly IReadOnlyList<string> Ops = ["replace", "insert_after", "insert_before", "delete"];

    /// <summary>Ops that change an existing block, and so need <see cref="BaseHash"/>.</summary>
    [JsonIgnore]
    public bool NeedsBaseHash => Op is "replace" or "delete";
}

/// <summary>
/// <see cref="SupersedeIds"/> are the pending suggestions the collab service rejects in the same transaction, within
/// the section's blocks (C7, C25.1): a section run lists its own section's earlier ones, never a person's, the
/// assistant's or an agent's; other authors send none. Left out when null. <see cref="MaxDeletionShare"/>, required in
/// direct mode, is the share of the section's text the patch may remove (<c>LiveSections:AutoDeleteThreshold</c>,
/// tightened by the section's deletion ledger): the collab service measures it on the document and refuses more with
/// 409 <c>large-deletion</c>, applying nothing (C7, C8, C25.3). A null <see cref="SectionId"/> is document scope (C3):
/// the top-level blocks outside live sections, sent as <c>"sectionId": null</c>.
/// </summary>
public sealed record CollabPatchRequest(
    Guid? SectionId,
    Guid SuggestionId,
    CollabPatchMode Mode,
    IReadOnlyList<CollabPatchEdit> Edits,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MaxDeletionShare = null)
{
    /// <summary>The most edits one patch may carry (C7).</summary>
    public const int MaxEdits = 40;

    /// <summary>The most Markdown one edit may carry, in UTF-8 bytes (C7).</summary>
    public const int MaxEditMarkdownBytes = 64 * 1024;

    // ---- Supersede by ID (CONTRACTS C7, C25.1) ----

    /// <summary>The most suggestions one patch may supersede (C7).</summary>
    public const int MaxSupersedeIds = 1000;

    /// <summary>The suggestions to reject first, in the section only (C25.1). Null sends none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SupersedeIds { get; init; }

    /// <summary>
    /// Refuses a request the collab service would reject anyway, before it is sent: more than <see cref="MaxEdits"/>
    /// edits, an unknown op, a replace or delete without a base hash, an edit other than a delete without Markdown,
    /// Markdown over <see cref="MaxEditMarkdownBytes"/>, a direct patch without a <see cref="MaxDeletionShare"/>
    /// from 0 to 1, or more than <see cref="MaxSupersedeIds"/> <see cref="SupersedeIds"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The edit at the index in the message is invalid.</exception>
    public void EnsureValid()
    {
        if (Edits.Count > MaxEdits)
            throw new RuleException(400, $"A patch carries at most {MaxEdits} edits.");
        if (SupersedeIds is { Count: > MaxSupersedeIds })
            throw new ArgumentException($"A patch supersedes at most {MaxSupersedeIds} suggestions.", nameof(SupersedeIds));
        // ---- Document scope (CONTRACTS C7) ----
        if (SectionId is null && SupersedeIds is not null)
            throw new ArgumentException("Only a section run supersedes: a document-scope patch sends no supersedeIds.", nameof(SupersedeIds));
        if (Mode == CollabPatchMode.Direct && MaxDeletionShare is null)
            throw new RuleException(400, "A direct patch needs its maximum deletion share.");
        if (MaxDeletionShare is { } share && (double.IsNaN(share) || share is < 0 or > 1))
            throw new RuleException(400, "The maximum deletion share is 0 to 1.");
        for (var i = 0; i < Edits.Count; i++)
        {
            var edit = Edits[i];
            if (!CollabPatchEdit.Ops.Contains(edit.Op))
                throw new RuleException(400, $"Edit {i}: unknown op '{edit.Op}'.");
            if (string.IsNullOrWhiteSpace(edit.Block))
                throw new RuleException(400, $"Edit {i}: a block id is required.");
            if (edit.NeedsBaseHash && string.IsNullOrWhiteSpace(edit.BaseHash))
                throw new RuleException(400, $"Edit {i}: {edit.Op} needs the block's base hash.");
            if (edit.Op != "delete" && edit.Markdown is null)
                throw new RuleException(400, $"Edit {i}: {edit.Op} needs Markdown.");
            if (edit.Markdown is not null && System.Text.Encoding.UTF8.GetByteCount(edit.Markdown) > MaxEditMarkdownBytes)
                throw new RuleException(400, $"Edit {i}: Markdown is over {MaxEditMarkdownBytes / 1024} KiB.");
        }
    }
}

/// <summary>
/// An edit the collab service didn't apply (CONTRACTS C3 <c>PatchConflict</c>): <see cref="Edit"/> is its index in
/// the request, <see cref="Reason"/> one of <see cref="CollabConflictReasons"/>.
/// </summary>
public sealed record CollabPatchConflict(int Edit, string Reason);

/// <summary>The conflict reasons C3 defines. Kept as strings, so a reason added later still reads.</summary>
public static class CollabConflictReasons
{
    public const string HashMismatch = "hash-mismatch";
    public const string MissingBlock = "missing-block";
    public const string OutsideSection = "outside-section";
    public const string PendingSuggestion = "pending-suggestion";

    // ---- Document scope (CONTRACTS C3) ----

    /// <summary>A replace or delete of a live section's own node, in document scope.</summary>
    public const string SectionNode = "section-node";
}

/// <summary>A version the collab service recorded.</summary>
public sealed record CollabVersionRef(Guid Id, int Number);

/// <summary>The versions recorded around an applied change.</summary>
public sealed record CollabVersionPair(CollabVersionRef Before, CollabVersionRef After);

/// <summary>
/// <see cref="Applied"/> holds the indexes of the edits that were applied, <see cref="Conflicts"/> the ones that
/// weren't and why. <see cref="Versions"/> is set only in direct mode when an edit was applied.
/// <see cref="Superseded"/> lists the suggestions of <see cref="CollabPatchRequest.SupersedeIds"/> the collab service
/// rejected in the same transaction (C7).
/// </summary>
/// <param name="EditBlocks">
/// One list per request edit, in order (C3): the document blocks holding that edit's change; empty for
/// a conflict. Null from a collab service that doesn't say.
/// </param>
public sealed record CollabPatchResult(
    IReadOnlyList<int> Applied,
    IReadOnlyList<CollabPatchConflict> Conflicts,
    Projection Projection,
    CollabVersionPair? Versions,
    IReadOnlyList<Guid>? Superseded = null,
    IReadOnlyList<IReadOnlyList<string>>? EditBlocks = null)
{
    // ---- The words a direct patch removed (CONTRACTS C7, C25.3) ----

    /// <summary>
    /// Direct mode: how many of the words the section showed before the patch (<see cref="CollabDeletion.TotalWords"/>)
    /// it no longer shows, as doc-core's <c>sectionDeletion</c> counts them. Null in suggest mode, or from a collab
    /// service that doesn't say.
    /// </summary>
    public CollabDeletion? Deletion { get; init; }
}

/// <summary>What a direct patch removed (C7 <c>deletion</c>): <see cref="RemovedWords"/> of the <see cref="TotalWords"/> its scope showed.</summary>
public sealed record CollabDeletion(int RemovedWords, int TotalWords);

/// <summary>
/// <see cref="Blocks"/> are the blocks to resolve, never empty: a suggestion is resolved where it was recorded, never
/// wherever its ID appears in the document (C7, C11).
/// </summary>
public sealed record CollabResolveRequest(
    CollabResolveAction Action,
    IReadOnlyList<string> Blocks,
    Guid UserId);

/// <summary><see cref="Versions"/> is set when accepting recorded BeforeAi and AfterAi versions.</summary>
/// <param name="ResolvedBlocks">The blocks whose marks this call accepted or rejected (C3).</param>
public sealed record CollabResolveResult(
    IReadOnlyList<string> RemainingBlocks, Projection Projection, CollabVersionPair? Versions, IReadOnlyList<string>? ResolvedBlocks = null);

/// <param name="ReopenedBlocks">The blocks that hold the suggestion again.</param>
public sealed record CollabUndoResult(IReadOnlyList<string> ReopenedBlocks, Projection Projection);

/// <summary>Wraps <see cref="WrapBlocks"/>, or inserts a new section after <see cref="AfterBlock"/> (or at the end).</summary>
public sealed record CollabLiveSectionRequest(
    Guid SectionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? WrapBlocks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AfterBlock,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Markdown);

public sealed record CollabRestoreResult(CollabVersionRef Version, Projection Projection);

/// <summary>An exported file.</summary>
public sealed record CollabFile(byte[] Content, string ContentType, string? FileName);

/// <summary>
/// A point inside a patchable block (CONTRACTS C19.2 <c>TextPoint</c>): <see cref="Offset"/> counts inline units in
/// document order (UTF-16 code units of text, 1 per inline leaf).
/// </summary>
public sealed record CollabTextPoint(string Block, int Offset);

/// <summary>The range a comment thread is anchored to, and the text the client saw there.</summary>
public sealed record CollabCommentAnchor(Guid ThreadId, CollabTextPoint Start, CollabTextPoint End, string Quote);

/// <summary>What the collab service marked: the blocks the range covers, its text (C2-normalized) and the projection.</summary>
public sealed record CollabCommentResult(IReadOnlyList<string> Blocks, string Quote, Projection Projection);
