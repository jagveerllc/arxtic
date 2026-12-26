using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// Gives every edit of a model's patch a verdict and reasons (CONTRACTS C8), resolves and verifies its citations, and
/// flags a patch that deletes too much.
/// </summary>
public interface IPatchValidator
{
    /// <summary>A section run's patch, in its section (C8).</summary>
    ValidatedPatch Validate(BlockPatch patch, SectionRunContext context);

    /// <summary>
    /// A patch by <paramref name="author"/> in <paramref name="scope"/> (C25.5). For a section run it is
    /// <see cref="Validate(BlockPatch, SectionRunContext)"/>; agents and the assistant build their context with
    /// <see cref="AuthoredPatchContext.For"/>.
    /// </summary>
    /// <exception cref="ArgumentException">A section run's patch in a scope other than its own section.</exception>
    ValidatedPatch Validate(BlockPatch patch, SectionRunContext context, PatchAuthor author, PatchScope scope);
}

/// <summary>
/// Limits for <see cref="PatchValidator"/>. The live sections backend sets them from <c>LiveSections:MaxEditsPerRun</c>
/// and <c>LiveSections:AutoDeleteThreshold</c>; the defaults match those settings' defaults.
/// </summary>
public sealed class PatchValidatorOptions
{
    /// <summary>Edits after this many are dropped with <see cref="EditReason.TooManyEdits"/>.</summary>
    public int MaxEdits { get; set; } = BlockPatchSchema.MaxEdits;

    /// <summary>The share of the section's words a patch may remove before it is a <c>LargeDeletion</c>.</summary>
    public double LargeDeletionThreshold { get; set; } = 0.4;
}

/// <summary>
/// The C8 rules:
/// <list type="bullet">
/// <item><b>Dropped:</b> an edit past <see cref="PatchValidatorOptions.MaxEdits"/>, on a block that isn't one of the
/// section's (<c>OutsideSection</c> when it's another block of the document, <c>UnknownBlock</c> otherwise), without
/// Markdown when it needs some, with an op the mode doesn't allow, or on a block an earlier edit already replaced or
/// deleted (<c>DuplicateBlock</c>; an insert next to a replaced block is fine, next to a deleted one isn't), or that
/// says again what people rejected (<c>AlreadyRejected</c>, <see cref="SectionRunContext.Rejected"/>).</item>
/// <item><b>Flagged:</b> no citation; a quote that doesn't verify; a number in the new Markdown that isn't in the
/// replaced block or in a verified quote; new Markdown holding default-ignorable characters, which don't show, next
/// to a figure (zero-width spaces, soft hyphens, joiners: they could change what it says), or a bidirectional control
/// anywhere; a link nothing supports. Character references are decoded first, as the document decodes them.</item>
/// </list>
/// A first fill (<see cref="SectionRunContext.FirstFill"/>, or any section holding only placeholder paragraphs) may
/// only replace placeholder paragraphs or insert after the title heading, whatever the mode.
/// Quote verification (CONTRACTS C8, citation rules 1–5):
/// <list type="number">
/// <item>A quote is C2-normalized and must be at least 8 characters. It matches exactly, or loosely (Markdown
/// punctuation and case ignored, struck-through text removed), and only on boundaries (<see cref="QuoteMatch"/>).</item>
/// <item>It matches the cited source's current text or upstream section's Markdown as one contiguous passage. A
/// single line copied with a diff marker matches without it (<c>+</c>: the current text; <c>-</c>: the removed
/// lines). A quote of several lines verifies line by line only when every line carries a diff marker, equals a
/// whole diff line of that kind, and the lines are in the diff's order and next to each other; in a quote that mixes
/// removed and added lines, each removed line must be followed by the added line at its position in the change
/// block.</item>
/// <item>A match only in removed lines supports a <c>delete</c>; for a replace or insert it doesn't verify, and no
/// removed line's numbers count as support.</item>
/// </list>
/// Numbers keep their sign and currency; see <see cref="Figures.Numbers"/>. The symbol right before a figure must be the one its
/// support has before it (<see cref="Figures.SymbolBefore"/>, C25.4).
/// <para>
/// <b>Agents and the assistant</b> (C25.5, <see cref="PatchAuthor"/>): an edit outside the scope is Dropped
/// <c>OutsideScope</c> (in document scope, one inside a live section), a replace or delete of a live section's node
/// <c>SectionNode</c>; <c>UnknownBlock</c>, <c>EmptyMarkdown</c>, <c>TooManyEdits</c> and <c>DuplicateBlock</c> as for
/// section runs. There are no mode or first-fill rules, and no citation isn't a flag. A cited web address
/// (<see cref="PatchCitation.Url"/>) is shown unverified and supports nothing.
/// </para>
/// </summary>
public sealed partial class PatchValidator : IPatchValidator
{
    public const int MinQuoteLength = 8;

    private readonly PatchValidatorOptions _options;

    public PatchValidator(IOptions<PatchValidatorOptions> options)
    {
        _options = options.Value;
    }

    public ValidatedPatch Validate(BlockPatch patch, SectionRunContext context) =>
        Validate(patch, context, PatchAuthor.SectionRun, PatchScope.Section(context.SectionId));

    public ValidatedPatch Validate(BlockPatch patch, SectionRunContext context, PatchAuthor author, PatchScope scope)
    {
        var authored = author != PatchAuthor.SectionRun;
        if (!authored && scope is not PatchScope.SectionScope)
            throw new RuleException(400, "A section run's patch is in its own section's scope.");
        var summary = patch.Summary.Trim();
        if (summary.Length > BlockPatchSchema.MaxSummaryLength)
            summary = summary[..BlockPatchSchema.MaxSummaryLength];
        // A selection narrows the blocks the context gives; the rest of the document is outside the scope.
        var scoped = authored && scope is PatchScope.BlocksScope selection
            ? context.Blocks.Where(b => selection.Ids.Contains(b.Id, StringComparer.Ordinal)).ToList()
            : context.Blocks;
        var rules = new Rules(authored, scope is PatchScope.DocumentScope, context.SectionNodes ?? new HashSet<string>(StringComparer.Ordinal));
        if (!patch.Changed || (scoped.Count == 0 && !(rules.Document && rules.SectionNodes.Count > 0)))
            return new ValidatedPatch(false, summary, [], false);

        var blocks = new Dictionary<string, SectionBlock>(StringComparer.Ordinal);
        foreach (var block in scoped)
            blocks.TryAdd(block.Id, block);
        var documentBlocks = authored && context.DocumentBlocks is { } all
            ? all
            : context.Outline.Select(o => o.Block).ToHashSet(StringComparer.Ordinal);
        var inputs = new CitationInputs(context);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var deletedAnywhere = EffectiveDeletes(patch, context, blocks, rules);

        var edits = new List<ValidatedEdit>(patch.Edits.Count);
        for (var index = 0; index < patch.Edits.Count; index++)
        {
            var edit = patch.Edits[index];
            var resolved = edit.Citations.Select(c => inputs.Resolve(c, edit.Op)).ToList();
            var citations = resolved.Select(r => r.Citation).ToList();
            var dropped = DropReasons(edit, index, context, blocks, documentBlocks, replaced, deleted, deletedAnywhere, rules);
            if (Repeats(edit, citations, context.Rejected))
                dropped.Add(EditReason.AlreadyRejected);
            if (dropped.Count > 0)
            {
                edits.Add(new ValidatedEdit(edit, EditVerdict.Dropped, dropped, citations));
                continue;
            }
            if (edit.Op == PatchOp.Replace)
                replaced.Add(edit.Block);
            else if (edit.Op == PatchOp.Delete)
                deleted.Add(edit.Block);

            var flags = new List<string>();
            Dictionary<string, string>? details = null;
            // Agents and the assistant may write without a citation (C25.5); a cited web address is only shown unverified.
            if (citations.Count == 0 && !authored)
                flags.Add(EditReason.NoCitation);
            else if (resolved.Any(c => !c.Citation.Verified && !c.Unverifiable))
                flags.Add(EditReason.CitationNotFound);
            if (edit.Op != PatchOp.Delete && UnsupportedNumber(edit, blocks, resolved) is { } number)
            {
                flags.Add(EditReason.UnsupportedNumber);
                if (number == EditReason.SymbolDetail)
                    details = new Dictionary<string, string> { [EditReason.UnsupportedNumber] = number };
            }
            if (edit.Op != PatchOp.Delete && Figures.HasHiddenCharacters(edit.Markdown))
                flags.Add(EditReason.HiddenCharacters);
            if (edit.Op != PatchOp.Delete && HasUnsupportedLink(edit, context, blocks, resolved, inputs))
                flags.Add(EditReason.UnsupportedLink);
            var against = Disagreeing(edit, citations, inputs);
            if (against.Count > 0)
                flags.Add(EditReason.SourcesDisagree);

            edits.Add(new ValidatedEdit(edit, flags.Count == 0 ? EditVerdict.Ok : EditVerdict.Flagged, flags, [.. citations, .. against]) { Details = details });
        }

        var kept = edits.Where(e => e.Verdict != EditVerdict.Dropped).ToList();
        return new ValidatedPatch(kept.Count > 0, summary, edits, IsLargeDeletion(kept, scoped, blocks));
    }

    /// <summary>
    /// How the patch's author is checked: a section run by C8, agents and the assistant by C25.5 (<see cref="Authored"/>),
    /// in document scope (<see cref="Document"/>) or not, with the live sections' nodes.
    /// </summary>
    private sealed record Rules(bool Authored, bool Document, IReadOnlySet<string> SectionNodes);

    private List<string> DropReasons(
        PatchEdit edit,
        int index,
        SectionRunContext context,
        Dictionary<string, SectionBlock> blocks,
        IReadOnlySet<string> documentBlocks,
        HashSet<string> replaced,
        HashSet<string> deleted,
        HashSet<string> deletedAnywhere,
        Rules rules)
    {
        var reasons = new List<string>();
        if (index >= _options.MaxEdits)
            reasons.Add(EditReason.TooManyEdits);
        if (rules.Authored)
        {
            // A live section's own node is never replaced or deleted; in document scope it is an anchor for inserts.
            if (rules.SectionNodes.Contains(edit.Block))
            {
                if (edit.Op is PatchOp.Replace or PatchOp.Delete)
                    reasons.Add(EditReason.SectionNode);
                else if (!rules.Document)
                    reasons.Add(EditReason.OutsideScope);
            }
            else if (!blocks.ContainsKey(edit.Block))
                reasons.Add(documentBlocks.Contains(edit.Block) ? EditReason.OutsideScope : EditReason.UnknownBlock);
        }
        else if (!blocks.ContainsKey(edit.Block))
            reasons.Add(documentBlocks.Contains(edit.Block) ? EditReason.OutsideSection : EditReason.UnknownBlock);
        if (edit.Op != PatchOp.Delete && string.IsNullOrWhiteSpace(edit.Markdown))
            reasons.Add(EditReason.EmptyMarkdown);
        if (!rules.Authored && !IsAllowed(context, edit))
            reasons.Add(EditReason.OpNotAllowed);
        var duplicate = edit.Op is PatchOp.Replace or PatchOp.Delete
            ? deleted.Contains(edit.Block) || replaced.Contains(edit.Block)
            : deletedAnywhere.Contains(edit.Block);
        if (duplicate)
            reasons.Add(EditReason.DuplicateBlock);
        return reasons;
    }

    /// <summary>
    /// Whether an edit says again what people rejected on its block (for an insert, anywhere in the section): the same
    /// text, or nothing but quotes the rejected edits already cited. One that also cites something new is a new change.
    /// </summary>
    private static bool Repeats(PatchEdit edit, IReadOnlyList<ResolvedCitation> citations, IReadOnlyList<RejectedEdit> rejected)
    {
        static bool Inserts(PatchOp op) => op is PatchOp.InsertAfter or PatchOp.InsertBefore;
        var same = rejected.Where(r => Inserts(edit.Op) ? Inserts(r.Op) : !Inserts(r.Op) && r.Block == edit.Block).ToList();
        if (same.Count == 0)
            return false;
        if (edit.Op == PatchOp.Delete
                ? same.Any(r => r.Op == PatchOp.Delete)
                : same.Any(r => r.Op != PatchOp.Delete && TextNormalization.NormalizeLoose(r.Markdown ?? "") == TextNormalization.NormalizeLoose(edit.Markdown ?? "")))
            return true;
        var quotes = same.SelectMany(r => r.Quotes).Select(q => (q.Input, Text: Prepared.Of(q.Quote))).ToList();
        var verified = citations.Where(c => c.Verified).ToList();
        return verified.Count > 0 && verified.All(c =>
        {
            var quote = Prepared.Of(c.Quote);
            return quotes.Any(q => q.Input == (c.SourceId ?? c.SectionId) && (q.Text.Contains(quote) || quote.Contains(q.Text)));
        });
    }

    /// <summary>
    /// What other inputs say instead of what the edit writes. Only what one really says now counts, and only next to a
    /// verified quote of another input: these quotes warn, and never support the edit.
    /// </summary>
    private static List<ResolvedCitation> Disagreeing(PatchEdit edit, IReadOnlyList<ResolvedCitation> citations, CitationInputs inputs)
    {
        static Guid? InputOf(ResolvedCitation c) => c.SourceId ?? c.SectionId;
        var followed = citations.Where(c => c.Verified).Select(InputOf).ToHashSet();
        return edit.Disagrees
            .Select(c => inputs.Resolve(c, PatchOp.Replace).Citation)
            .Where(c => c.Verified && followed.Any(id => id != InputOf(c)))
            .Select(c => c with { Disagrees = true })
            .ToList();
    }

    /// <summary>
    /// The blocks the patch's deletes really remove (rule 6): a delete that would be dropped, including as a duplicate
    /// of an earlier replace or delete, leaves its block in place. An insert next to one of these blocks has no
    /// anchor, whatever the order of the edits.
    /// </summary>
    private HashSet<string> EffectiveDeletes(BlockPatch patch, SectionRunContext context, Dictionary<string, SectionBlock> blocks, Rules rules)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var deletes = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < patch.Edits.Count && index < _options.MaxEdits; index++)
        {
            var edit = patch.Edits[index];
            if (edit.Op is not (PatchOp.Replace or PatchOp.Delete) || !blocks.ContainsKey(edit.Block) ||
                (!rules.Authored && !IsAllowed(context, edit)) ||
                (edit.Op == PatchOp.Replace && string.IsNullOrWhiteSpace(edit.Markdown)) || !touched.Add(edit.Block))
                continue;
            if (edit.Op == PatchOp.Delete)
                deletes.Add(edit.Block);
        }
        return deletes;
    }

    /// <summary>
    /// Keep current allows every op; Watch never edits. Add new items only inserts at the ends (C8): before
    /// the first block after a leading heading (the title), or after the last block; after the heading when the section
    /// holds only it (or it and the placeholder). A placeholder paragraph may be replaced. A first fill (a section
    /// holding only placeholders), in any mode, only replaces placeholders or inserts after the title heading.
    /// </summary>
    private static bool IsAllowed(SectionRunContext context, PatchEdit edit) => context.Mode switch
    {
        SectionMode.KeepCurrent or SectionMode.AddItems when IsFirstFill(context) => IsAllowedFirstFill(edit, context.Blocks, context.SectionTitle),
        SectionMode.KeepCurrent => true,
        SectionMode.AddItems => IsAllowedAddition(edit, context.Blocks, context.SectionTitle),
        _ => false
    };

    /// <summary>
    /// A first fill: the run says so, or the section holds only placeholder paragraphs (below its title heading), in
    /// any mode (CONTRACTS C8).
    /// </summary>
    private static bool IsFirstFill(SectionRunContext context) =>
        context.FirstFill || SectionLayout.OnlyPlaceholder(context.Blocks, context.SectionTitle);

    /// <summary>
    /// A first fill writes into the section's placeholders, or after its title heading (C8, <c>SectionLayout</c>). The
    /// title heading itself is never replaced or deleted.
    /// </summary>
    private static bool IsAllowedFirstFill(PatchEdit edit, IReadOnlyList<SectionBlock> blocks, string? title)
    {
        var heading = SectionLayout.LeadingHeading(blocks, title);
        return edit.Op switch
        {
            PatchOp.Replace => SectionLayout.Content(blocks, title).Any(b => b.Id == edit.Block && SectionLayout.IsPlaceholder(b)),
            PatchOp.InsertAfter => heading is not null && edit.Block == heading.Id,
            _ => false
        };
    }

    private static bool IsAllowedAddition(PatchEdit edit, IReadOnlyList<SectionBlock> blocks, string? title)
    {
        var content = SectionLayout.Content(blocks, title);
        var heading = SectionLayout.LeadingHeading(blocks, title);
        return edit.Op switch
        {
            PatchOp.InsertBefore => content.Count > 0 && edit.Block == content[0].Id,
            PatchOp.InsertAfter => edit.Block == blocks[^1].Id ||
                                   (heading is not null && edit.Block == heading.Id && content.All(SectionLayout.IsPlaceholder)),
            // Only the first fill writes into a placeholder; an empty paragraph elsewhere can't be written into.
            PatchOp.Replace => SectionLayout.OnlyPlaceholder(blocks, title) && content.Any(b => b.Id == edit.Block),
            _ => false
        };
    }

    /// <summary>
    /// A number of the new Markdown is supported by the replaced block or by the current-text part of a verified
    /// quote (struck-through text excluded). A number without a currency is also supported by the same number with
    /// one (dropping the currency isn't a new figure); one with a currency needs that currency (CONTRACTS C8, rule 5).
    /// A verified quote of a feed's entry also supports that entry's title, word for word, and its date (rule 8).
    /// A supported number read with a symbol (<see cref="Figures.SymbolBefore"/>) needs the same symbol before the same number
    /// in that support (C25.4): <c>≳20</c> isn't <c>20</c>. Null when every number is supported; else
    /// <see cref="EditReason.UnsupportedNumber"/>, or <see cref="EditReason.SymbolDetail"/> when only a symbol isn't.
    /// </summary>
    private static string? UnsupportedNumber(PatchEdit edit, Dictionary<string, SectionBlock> blocks, List<ResolvedQuote> citations)
    {
        var support = new List<string>();
        if (edit.Op == PatchOp.Replace && blocks.TryGetValue(edit.Block, out var old))
        {
            support.Add(CharacterReferences.Decode(old.Markdown));
            support.Add(old.Text);
        }
        foreach (var citation in citations.Where(c => c.Citation.Verified && c.Support is not null))
            support.Add(TextNormalization.RemoveStrikethrough(citation.Support!));

        var markdown = StripLinksAndListMarkers(CharacterReferences.Decode(edit.Markdown));
        var entries = citations.Select(c => c.Entry).OfType<DatedEntry>().Distinct().ToList();
        if (entries.Count > 0)
        {
            var written = Prepared.Of(markdown);
            support.AddRange(entries.Where(e => e.IsNamedIn(written)).Select(e => TextNormalization.RemoveStrikethrough(e.Title)));
            markdown = WrittenDates.Without(markdown, entries.SelectMany(e => e.Dates).ToHashSet());
        }

        var supported = support.SelectMany(Figures.Numbers).ToList();
        var exact = supported.Select(n => n.Canonical).ToHashSet(StringComparer.Ordinal);
        var bare = supported.Select(n => n.Bare).ToHashSet(StringComparer.Ordinal);
        if (Figures.Numbers(markdown).Any(n => !exact.Contains(n.Canonical) && !(n.Currency is null && bare.Contains(n.Bare))))
            return EditReason.UnsupportedNumber;

        var symbols = support.SelectMany(Figures.WithSymbols).Where(f => f.Symbol is not null).Select(f => (f.Token.Bare, f.Symbol!)).ToHashSet();
        return Figures.WithSymbols(markdown).Any(f => f.Symbol is not null && !symbols.Contains((f.Token.Bare, f.Symbol)))
            ? EditReason.SymbolDetail
            : null;
    }

    /// <summary>
    /// A link of the new Markdown (<see cref="MarkdownLinks"/>) that nothing supports (CONTRACTS C8): its href isn't in
    /// the replaced block, in a verified quote, in the text or address of a source or upstream section the edit
    /// cites, or among the links of the entries the run was told to add.
    /// </summary>
    private static bool HasUnsupportedLink(
        PatchEdit edit, SectionRunContext context, Dictionary<string, SectionBlock> blocks, List<ResolvedQuote> citations,
        CitationInputs inputs)
    {
        var links = MarkdownLinks.In(edit.Markdown);
        if (links.Count == 0)
            return false;
        var texts = new List<string?>();
        if (edit.Op == PatchOp.Replace && blocks.TryGetValue(edit.Block, out var old))
            texts.Add(old.Markdown);
        foreach (var citation in citations)
        {
            if (citation.Citation.Verified)
                texts.Add(citation.Citation.Quote);
            texts.AddRange(inputs.TextsOf(citation.Citation.Key));
        }
        texts.AddRange((context.NewItems ?? []).Select(i => i.Url));
        var support = new MarkdownLinks.Support(texts);
        return links.Any(link => !support.Supports(link));
    }

    /// <summary>Link and image destinations, bare URLs and ordered-list markers carry no figures to check.</summary>
    private static string StripLinksAndListMarkers(string markdown)
    {
        var text = LinkDestination.Replace(markdown, "]");
        text = BareUrl().Replace(text, " ");
        return OrderedListMarker().Replace(text, "$1");
    }

    /// <summary>
    /// Whether the patch removes more than the threshold of the section's words. Placeholder paragraphs count on
    /// neither side (C8): replacing the placeholder deletes nothing anyone wrote. A replace keeps only the words of
    /// its Markdown a reader is sure to see (<see cref="VisibleText"/>): words in a link's destination, a comment or
    /// code don't count as kept.
    /// </summary>
    private bool IsLargeDeletion(List<ValidatedEdit> edits, IReadOnlyList<SectionBlock> section, Dictionary<string, SectionBlock> blocks)
    {
        var total = SectionWords.Count(section);
        if (total == 0)
            return false;

        var removed = 0;
        foreach (var edit in edits)
        {
            if (!blocks.TryGetValue(edit.Edit.Block, out var old) || SectionLayout.IsPlaceholder(old))
                continue;
            if (edit.Edit.Op == PatchOp.Delete)
            {
                removed += Words(old.Text).Count;
            }
            else if (edit.Edit.Op == PatchOp.Replace)
            {
                var remaining = Words(VisibleText.Of(edit.Edit.Markdown)).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
                foreach (var word in Words(old.Text))
                {
                    if (remaining.TryGetValue(word, out var count) && count > 0)
                        remaining[word] = count - 1;
                    else
                        removed++;
                }
            }
        }

        return (double)removed / total > _options.LargeDeletionThreshold;
    }

    private static List<string> Words(string text) => SectionWords.Of(text);

    // Without backtracking: a patch may open many destinations and close none.
    private static readonly Regex LinkDestination = new(@"\]\([^)\s]*(?:\s+""[^""]*"")?\)", RegexOptions.NonBacktracking);

    [GeneratedRegex(@"\b(?:https?|arxtic-[a-z]+):[^\s)>\]]+")]
    private static partial Regex BareUrl();

    [GeneratedRegex(@"(?m)^([^\S\n]*)\d+[.)](?=\s)")]
    private static partial Regex OrderedListMarker();
}
