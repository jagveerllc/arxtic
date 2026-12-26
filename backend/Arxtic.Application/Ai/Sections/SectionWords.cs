using System.Globalization;
using System.Text;
using Arxtic.Application.Documents.Collab;

namespace Arxtic.Application.Ai.Sections;

/// <summary>
/// Words as the patch checks count them (CONTRACTS C8 <c>LargeDeletion</c>, C25.3 the deletion ledger): runs of letters,
/// digits and combining marks of the C2-normalized text, lowercased with final sigma folded, as doc-core's
/// <c>textWords</c> splits them (packages/doc-core/test/fixtures/words.json holds the cases both check). The text is
/// read by Unicode scalar, so letters outside the Basic Multilingual Plane count too. A section's words leave out its
/// placeholder paragraphs.
/// </summary>
public static class SectionWords
{
    private const char FinalSigma = '\u03C2';
    private const char Sigma = '\u03C3';

    /// <summary>The words of <paramref name="text"/>.</summary>
    public static List<string> Of(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in TextNormalization.Normalize(text).EnumerateRunes())
        {
            if (IsWordPart(rune))
            {
                var lower = Rune.ToLowerInvariant(rune);
                word.Append(lower.Value == FinalSigma ? Sigma.ToString() : lower.ToString());
            }
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }
        if (word.Length > 0)
            words.Add(word.ToString());
        return words;
    }

    /// <summary>How many words the blocks' accepted text holds, placeholder paragraphs left out.</summary>
    public static int Count(IEnumerable<SectionBlock> blocks) =>
        blocks.Where(b => !SectionLayout.IsPlaceholder(b)).Sum(b => Of(b.Text).Count);

    /// <summary>
    /// What a change removed, as doc-core's <c>sectionDeletion</c> measures it (a multiset of words, placeholder paragraphs
    /// left out): how many of the words <paramref name="before"/> showed <paramref name="after"/> no longer shows. For a
    /// direct patch whose answer, which carries the collab service's own count, was lost.
    /// </summary>
    public static CollabDeletion Deletion(IEnumerable<SectionBlock> before, IEnumerable<SectionBlock> after)
    {
        var old = before.Where(b => !SectionLayout.IsPlaceholder(b)).SelectMany(b => Of(b.Text)).ToList();
        var kept = after.Where(b => !SectionLayout.IsPlaceholder(b)).SelectMany(b => Of(b.Text))
            .GroupBy(w => w, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var removed = 0;
        foreach (var word in old)
        {
            if (kept.TryGetValue(word, out var n) && n > 0)
                kept[word] = n - 1;
            else
                removed++;
        }
        return new CollabDeletion(removed, old.Count);
    }

    private static bool IsWordPart(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => true,
        _ => false,
    };
}
