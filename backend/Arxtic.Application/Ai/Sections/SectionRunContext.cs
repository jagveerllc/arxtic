using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// What a live section does when its inputs change. Shared with the live sections backend, which stores it.
/// </summary>
public enum SectionMode
{
    /// <summary>The model returns a patch against the section's blocks, or no change.</summary>
    KeepCurrent,

    /// <summary>The model writes entries for new source items, inserted before the first or after the last block.</summary>
    AddItems,

    /// <summary>No model call: the section is only marked stale.</summary>
    Watch
}

/// <summary>A heading of the document outline (read-only context).</summary>
public sealed record OutlineItem(string Block, int Level, string Text);

/// <summary>A patchable block of the section, from the projection (CONTRACTS C5).</summary>
/// <param name="Text">C2-normalized accepted text.</param>
/// <param name="Hash">The block hash the collab service checks a patch's base against.</param>
public sealed record SectionBlock(string Id, string Type, string Markdown, string Text, string Hash);

/// <summary>An upstream section the run reads, numbered <c>u1</c>, <c>u2</c>... in the prompt.</summary>
public sealed record UpstreamPromptItem(string Key, Guid SectionId, string Title, string Markdown);

/// <summary>
/// One source as gathered for a run, before it is fitted into the prompt by <see cref="ISourceDigest"/>.
/// </summary>
/// <param name="Key"><c>s1</c>, <c>s2</c>... as numbered in the prompt.</param>
/// <param name="Text">The current normalized text of the latest successful snapshot.</param>
/// <param name="Diff">The unified diff since the snapshot the section last used, when there is one.</param>
/// <param name="ContentHash">The snapshot's content hash; summaries are cached by it (with the diff and budget).</param>
public sealed record SourceInput(
    string Key,
    Guid SourceId,
    Guid? SnapshotId,
    string Name,
    string Connector,
    string? Url,
    DateTimeOffset FetchedAt,
    string Text,
    string? Diff,
    string? ContentHash = null)
{
    /// <summary>
    /// What to look for when the text doesn't fit its budget and retrieval is on (C43.4): a section run's title,
    /// instruction and current text, or the assistant's query. Null reads excerpts as without retrieval.
    /// </summary>
    public string? RetrievalQuery { get; init; }

    /// <summary>Who is charged for looking for it.</summary>
    public Guid? RetrievalUserId { get; init; }
}

/// <summary>
/// One source as the model sees it. <see cref="Text"/> and <see cref="Diff"/> are what goes in the prompt (fitted to
/// the token budget); citations are checked against <see cref="FullText"/> and <see cref="FullDiff"/>.
/// </summary>
/// <param name="Summarized">True when <see cref="Text"/> is a summary (excerpts) of the source rather than all of it.</param>
public sealed record SourcePromptItem(
    string Key,
    Guid SourceId,
    Guid? SnapshotId,
    string Name,
    string Connector,
    string? Url,
    DateTimeOffset FetchedAt,
    string? Diff,
    string Text,
    bool Summarized)
{
    /// <summary>The complete current text when <see cref="Text"/> was shortened; otherwise null.</summary>
    public string? FullText { get; init; }

    /// <summary>The complete diff when <see cref="Diff"/> was shortened; otherwise null.</summary>
    public string? FullDiff { get; init; }

    /// <summary>
    /// What a summary took in this call, from the default model. Null when none was asked for (also when it was still known).
    /// </summary>
    public AiUsage? Usage { get; init; }

    /// <summary>The text citations are checked against.</summary>
    public string VerifyText => FullText ?? Text;

    /// <summary>The diff citations are checked against, when there is one.</summary>
    public string? VerifyDiff => FullDiff ?? Diff;
}

/// <summary>
/// Everything a section run gives the model and the validator.
/// </summary>
/// <param name="Outline">The document's headings, including those outside the section.</param>
/// <param name="Blocks">The section's patchable blocks in document order (at least one).</param>
public sealed record SectionRunContext(
    string DocumentTitle,
    string? Brief,
    IReadOnlyList<OutlineItem> Outline,
    Guid SectionId,
    string SectionTitle,
    string Instruction,
    SectionMode Mode,
    IReadOnlyList<SectionBlock> Blocks,
    IReadOnlyList<SourcePromptItem> Sources,
    IReadOnlyList<UpstreamPromptItem> Upstream)
{
    /// <summary>
    /// Add new items: exactly the entries to write, newest first (CONTRACTS C9). Null when the run isn't
    /// told which entries are new.
    /// </summary>
    public IReadOnlyList<NewItemPrompt>? NewItems { get; init; }

    /// <summary>Where Add new items entries go.</summary>
    public ItemPosition AddPosition { get; init; } = ItemPosition.Top;

    /// <summary>
    /// An Add new items section's first fill through the model, which the prompt asks for as Keep current: the patch
    /// may only replace placeholder paragraphs or insert after the title heading (CONTRACTS C8).
    /// </summary>
    public bool FirstFill { get; init; }

    /// <summary>What people rejected and the sources still say: told to the model, and dropped when it comes back anyway.</summary>
    public IReadOnlyList<RejectedEdit> Rejected { get; init; } = [];

    /// <summary>
    /// Agents and the assistant (C25.5): every block ID of the document, live sections' nodes included, so an edit on
    /// one outside <see cref="Blocks"/> is <c>OutsideScope</c> rather than <c>UnknownBlock</c>. Null for a section run,
    /// which tells them apart by the outline.
    /// </summary>
    public IReadOnlySet<string>? DocumentBlocks { get; init; }

    /// <summary>Agents and the assistant (C25.5): the live sections' own nodes, which may never be replaced or deleted.</summary>
    public IReadOnlySet<string>? SectionNodes { get; init; }
}

/// <summary>
/// An edit of this section that people rejected, while its sources still say what it cited: the run doesn't suggest it
/// again (CONTRACTS C11). <paramref name="Quotes"/> are its verified quotes, by the source or section they came from;
/// <paramref name="Reason"/> why they rejected it, if they said so.
/// </summary>
public sealed record RejectedEdit(
    string Block, PatchOp Op, string? Markdown, IReadOnlyList<(Guid Input, string Quote)> Quotes, RejectReason? Reason = null);

/// <summary>An entry an Add new items run writes: its key, title, link and date, as the source gave them (untrusted).</summary>
public sealed record NewItemPrompt(string Key, string? Title, string? Url, DateTimeOffset? PublishedAt);

public enum ItemPosition
{
    Top,
    Bottom
}
