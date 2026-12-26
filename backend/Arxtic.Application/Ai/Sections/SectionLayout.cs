namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// How a live section's blocks are read for Add new items and first fills (CONTRACTS C8):
/// a <b>title heading</b> (the first block, when it is a heading whose text is the section's
/// title) is not content; a <b>placeholder paragraph</b> is what a new section holds until its first fill, and is
/// replaced, never inserted around.
/// </summary>
public static class SectionLayout
{
    /// <summary>The placeholder Markdown a new section holds (the collab service may write it with either emphasis).</summary>
    public static readonly IReadOnlySet<string> PlaceholderMarkdown = new HashSet<string>(StringComparer.Ordinal)
    {
        "_Arxtic fills this in._",
        "*Arxtic fills this in.*"
    };

    /// <summary>
    /// A paragraph whose whole Markdown, trimmed, is exactly the placeholder, or an empty paragraph: an exact match,
    /// not case-folded, not another block type, nothing else in it.
    /// </summary>
    public static bool IsPlaceholder(SectionBlock block) =>
        block.Type == "paragraph" && (block.Markdown.Trim().Length == 0 || PlaceholderMarkdown.Contains(block.Markdown.Trim()));

    /// <summary>
    /// The section's title block: its first block, when that is a heading whose text equals the section's
    /// <paramref name="title"/> (trimmed, whitespace collapsed, case-insensitive). Any other heading (an entry that is a
    /// heading, a second level of headings) is content. Templates' headings are their sections' titles.
    /// </summary>
    public static SectionBlock? LeadingHeading(IReadOnlyList<SectionBlock> blocks, string? title) =>
        blocks.Count > 0 && blocks[0].Type == "heading" && !string.IsNullOrWhiteSpace(title) &&
        string.Equals(Collapse(blocks[0].Text), Collapse(title), StringComparison.OrdinalIgnoreCase)
            ? blocks[0]
            : null;

    /// <summary>The section's content: its blocks after its title heading.</summary>
    public static IReadOnlyList<SectionBlock> Content(IReadOnlyList<SectionBlock> blocks, string? title) =>
        LeadingHeading(blocks, title) is null ? blocks : blocks.Skip(1).ToList();

    /// <summary>Whether the section's content is only placeholder paragraphs (its title heading may stand above): a first fill.</summary>
    public static bool OnlyPlaceholder(IReadOnlyList<SectionBlock> blocks, string? title)
    {
        var content = Content(blocks, title);
        return content.Count > 0 && content.All(IsPlaceholder);
    }

    private static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Where Add new items entries go: before the first content block for the top, after the last block for the
    /// bottom; after the title heading when the section holds only it (or it and its placeholder). The returned op
    /// is <c>insert_before</c> or <c>insert_after</c>.
    /// </summary>
    public static (string Op, SectionBlock Anchor) InsertPoint(IReadOnlyList<SectionBlock> blocks, string? title, bool top)
    {
        var content = Content(blocks, title).Where(b => !IsPlaceholder(b)).ToList();
        if (content.Count == 0)
            return ("insert_after", LeadingHeading(blocks, title) ?? blocks[^1]);
        return top ? ("insert_before", content[0]) : ("insert_after", blocks[^1]);
    }
}
