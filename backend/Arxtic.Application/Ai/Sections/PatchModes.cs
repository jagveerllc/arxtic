using Arxtic.Domain.Documents;

namespace Arxtic.Application.Ai.Sections;

/// <summary>Who wrote a patch (CONTRACTS C25.5): the rules differ for a section run and for agents and the assistant.</summary>
public enum PatchAuthor
{
    /// <summary>A live section's run: C8 as it is (modes, first fills, every edit cited).</summary>
    SectionRun,

    /// <summary>An agent through MCP (C27).</summary>
    Agent,

    /// <summary>The assistant (C28).</summary>
    Assistant
}

/// <summary>
/// The blocks a patch may change (CONTRACTS C25.5, C3): a live section's (<see cref="Section"/>), the document's
/// top-level blocks outside live sections (<see cref="Document"/>), or a selection (<see cref="Blocks"/>).
/// </summary>
public abstract record PatchScope
{
    private PatchScope() { }

    public static PatchScope Section(Guid sectionId) => new SectionScope(sectionId);

    public static PatchScope Document { get; } = new DocumentScope();

    public static PatchScope Blocks(IEnumerable<string> ids) => new BlocksScope(ids.Distinct(StringComparer.Ordinal).ToList());

    /// <summary>A live section's blocks.</summary>
    public sealed record SectionScope(Guid SectionId) : PatchScope;

    /// <summary>The top-level blocks outside live sections; an insert next to a live section's node is allowed.</summary>
    public sealed record DocumentScope : PatchScope;

    /// <summary>Only these blocks (the assistant's selection).</summary>
    public sealed record BlocksScope(IReadOnlyList<string> Ids) : PatchScope;
}

/// <summary>
/// The <see cref="SectionRunContext"/> an agent's or the assistant's patch is checked against (CONTRACTS C25.5), built
/// from the document's projection: the scope's blocks, every block of the document (so a block elsewhere is
/// <c>OutsideScope</c>, not <c>UnknownBlock</c>), and the live sections' own nodes (<c>SectionNode</c>).
/// <para>
/// Citations name what they cite by ID: a <see cref="PatchCitation"/> whose <see cref="PatchCitation.Source"/> is a
/// source's ID is checked against that source's text (the caller passes its latest successful snapshot), one whose
/// <see cref="PatchCitation.Source"/> is a live section's ID against that section's Markdown, and one with a
/// <see cref="PatchCitation.Url"/> is shown unverified and supports nothing.
/// </para>
/// </summary>
public static class AuthoredPatchContext
{
    /// <param name="sources">The sources the patch may cite, each with its latest successful snapshot's text; their keys become their IDs.</param>
    /// <param name="sections">The live sections the patch may cite, with their Markdown; their keys become their IDs.</param>
    public static SectionRunContext For(
        Projection projection, PatchScope scope, string documentTitle,
        IReadOnlyList<SourcePromptItem> sources, IReadOnlyList<UpstreamPromptItem> sections)
    {
        IEnumerable<ProjectionBlock> inScope = scope switch
        {
            PatchScope.SectionScope s => projection.BlocksOf(s.SectionId),
            // An embedded section is a node like a live section's: an anchor for inserts, never replaced or deleted (C42.1).
            PatchScope.DocumentScope => projection.Blocks.Where(b => b.SectionId is null && !b.IsEmbed),
            PatchScope.BlocksScope b => projection.Blocks.Where(x => b.Ids.Contains(x.Id, StringComparer.Ordinal) && !x.IsEmbed),
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
        var sectionNodes = projection.Sections.Select(s => s.Block)
            .Concat(projection.Blocks.Where(b => b.IsEmbed).Select(b => b.Id)).ToHashSet(StringComparer.Ordinal);
        var everything = projection.Blocks.Select(b => b.Id).Concat(sectionNodes).ToHashSet(StringComparer.Ordinal);
        var sectionId = scope is PatchScope.SectionScope section ? section.SectionId : Guid.Empty;
        return new SectionRunContext(
            documentTitle, null, projection.Outline.Select(o => new OutlineItem(o.Block, o.Level, o.Text)).ToList(),
            sectionId, documentTitle, string.Empty, SectionMode.KeepCurrent,
            inScope.Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList(),
            sources.Select(s => s with { Key = s.SourceId.ToString() }).ToList(),
            sections.Select(s => s with { Key = s.SectionId.ToString() }).ToList())
        {
            DocumentBlocks = everything,
            SectionNodes = sectionNodes
        };
    }
}
