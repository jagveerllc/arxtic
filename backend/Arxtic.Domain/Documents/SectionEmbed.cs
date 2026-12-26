using Arxtic.Domain.Collaboration;
using Arxtic.Domain.LiveSections;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's embed of another document's live section (CONTRACTS C42.4 <c>section_embeds</c>), as
/// <c>EmbedSweep</c> last found it in the host's stored projection. It serves counts and lists only ("Shown in 3
/// documents", the section's delete confirmation, <c>embedded-in</c>): the embed route reads the host's projection
/// itself, so a new embed never waits for the sweep.
/// </summary>
public class SectionEmbed
{
    /// <summary>The host document (B).</summary>
    public Guid DocumentId { get; private set; }

    /// <summary>The <c>sectionEmbed</c> block's ID in the host.</summary>
    public string BlockId { get; private set; } = string.Empty;

    public Guid SectionId { get; private set; }

    /// <summary>The host's workspace.</summary>
    public Guid WorkspaceId { get; private set; }

    /// <summary>
    /// The section's document (A) when the sweep last found the section in the host's workspace, kept after the section
    /// is deleted, so members are told it was removed rather than that they can't see it; null when it never was.
    /// </summary>
    public Guid? SourceDocumentId { get; private set; }

    public DateTime FirstSeenAt { get; private set; }
    public DateTime LastSeenAt { get; private set; }

    private SectionEmbed() { } // For EF Core

    public SectionEmbed(Guid documentId, string blockId, Guid sectionId, Guid workspaceId, Guid? sourceDocumentId, DateTime now)
    {
        DocumentId = documentId;
        BlockId = blockId;
        SectionId = sectionId;
        WorkspaceId = workspaceId;
        SourceDocumentId = sourceDocumentId;
        FirstSeenAt = now;
        LastSeenAt = now;
    }

    /// <summary>The sweep found it again; a known source document is kept when the section is gone now.</summary>
    public void Seen(Guid sectionId, Guid? sourceDocumentId, DateTime now)
    {
        if (sectionId != SectionId)
        {
            SectionId = sectionId;
            SourceDocumentId = null;
            FirstSeenAt = now;
        }
        if (sourceDocumentId is not null)
            SourceDocumentId = sourceDocumentId;
        LastSeenAt = now;
    }
}

/// <summary>
/// A live value a member put in a document (CONTRACTS C42.8 <c>live_values</c>): the document shows what the section says,
/// and the worker keeps it so. Only a value listed here is ever written, so nobody reads a section by naming it in a
/// document's text.
/// </summary>
public class LiveValue
{
    /// <summary>The document that shows it.</summary>
    public Guid DocumentId { get; private set; }

    public Guid SectionId { get; private set; }

    private LiveValue() { } // For EF Core

    public LiveValue(Guid documentId, Guid sectionId)
    {
        DocumentId = documentId;
        SectionId = sectionId;
    }
}

/// <summary>A live value whose document says something else than its section does now.</summary>
public sealed record OutdatedValue(Guid DocumentId, Guid SectionId, string Text);

/// <summary>An embed a host's stored projection lists: the block, and the section it shows.</summary>
public sealed record HostEmbed(string Block, Guid SectionId);

/// <summary>The embeds of one stored projection (C42.4), for <c>EmbedSweep</c>.</summary>
public sealed record ProjectionEmbeds(Guid DocumentId, Guid WorkspaceId, DateTime UpdatedAt, IReadOnlyList<HostEmbed> Embeds);

/// <summary>An attached live section the picker offers (C42.6 <c>EmbeddableSection</c>), with its document.</summary>
public sealed record EmbeddableSectionRow(
    Guid SectionId, string Title, Guid DocumentId, string DocumentTitle, LiveSectionMode Mode, DateTime? LastChangedAt, string? Value = null);

public interface ISectionEmbedRepository
{
    /// <summary>
    /// Stored projections updated after <paramref name="after"/> (in update time, then document order) and at least
    /// <paramref name="settle"/> ago, at most <paramref name="limit"/>, each with its host's workspace and the embeds it
    /// lists (entries whose section ID isn't a UUID left out). A projection of a deleted document isn't listed.
    /// </summary>
    Task<IReadOnlyList<ProjectionEmbeds>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default);

    /// <summary>The sweep's stored place (<c>sweep_cursors</c>, under <paramref name="name"/>), or null before its first sweep.</summary>
    Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default);

    Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default);

    /// <summary>The host's rows, by block.</summary>
    Task<IReadOnlyList<SectionEmbed>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the host's rows match <paramref name="embeds"/> (one per block; the first wins for a block listed twice):
    /// new blocks are added, the rest marked seen at <paramref name="now"/>, and rows of blocks no longer listed
    /// deleted. <paramref name="sources"/> gives the section's document where it is in the host's workspace now.
    /// </summary>
    Task ReplaceAsync(
        Guid documentId, Guid workspaceId, IReadOnlyList<HostEmbed> embeds, IReadOnlyDictionary<Guid, Guid> sources, DateTime now,
        CancellationToken cancellationToken = default);

    /// <summary>The document the host last saw the section in (<see cref="SectionEmbed.SourceDocumentId"/>), or null.</summary>
    Task<Guid?> GetSourceDocumentAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Attached live sections of the workspace's documents outside the trash, other than the <paramref name="excluded"/>,
    /// whose title or document title holds <paramref name="query"/> (case-insensitive; every section when empty), most
    /// recently changed first, at most <paramref name="limit"/>. With <paramref name="valuesFor"/>, only those that say a
    /// value that document may show (<see cref="EmbeddableSectionRow.Value"/>).
    /// </summary>
    Task<IReadOnlyList<EmbeddableSectionRow>> SearchSectionsAsync(
        Guid workspaceId, string? query, IReadOnlyCollection<Guid> excluded, Guid? valuesFor, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The hosts in the workspace, outside the trash, that show each section as an embed or as a live value (another
    /// workspace's never count), by section: each host once, never the section's own document for a value.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListHostsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default);

    /// <summary>Keeps these sections' values current in the document from now on (C42.8); one already kept stays.</summary>
    Task KeepValuesAsync(Guid documentId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default);

    /// <summary>The sections whose values are kept current in the document.</summary>
    Task<IReadOnlyList<Guid>> ListKeptValuesAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The kept values, in or from <paramref name="documentIds"/>, whose document says something else than the section
    /// does. Never into or out of the trash, nor out of a restricted document into another (C16.9).
    /// </summary>
    Task<IReadOnlyList<OutdatedValue>> ListOutdatedValuesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default);
}
