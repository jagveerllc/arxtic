using System.Text;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Documents.Search;

namespace Arxtic.Application.Answers;

/// <summary>
/// What a question looks for (C49.2): its words without the ones every question has ("what", "the", "our"...), each
/// with a search prefix (<see cref="Stems"/>): a conservative English suffix cut, so "policies" finds "policy" and
/// "pricing" finds "price". Words keep inner punctuation as the search does (<c>v0.3.0</c>, <c>report.pdf</c>). A
/// follow-up's words come first, then its earlier question's, at most <see cref="MaxTerms"/> in all.
/// </summary>
public sealed partial record QuestionTerms(IReadOnlyList<string> Words, IReadOnlyList<string> Stems)
{
    public const int MaxTerms = 8;

    /// <summary>A stem is never shorter than this, so a cut word still names something.</summary>
    public const int MinStem = 4;

    public bool IsEmpty => Words.Count == 0;

    public static QuestionTerms From(string question, string? earlier = null)
    {
        var words = new List<string>();
        foreach (var text in new[] { question, earlier })
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;
            foreach (var word in WordsOf(text))
            {
                if (words.Count == MaxTerms)
                    break;
                if (!words.Contains(word, StringComparer.Ordinal))
                    words.Add(word);
            }
        }
        return new QuestionTerms(words, words.Select(Stem).ToList());
    }

    /// <summary>
    /// The question's words in order, as text is indexed (C2 NFKC, <c>&lt;</c> and <c>&gt;</c> made spaces,
    /// lower-cased), each trimmed of the punctuation around it; without stop words and one-letter words.
    /// </summary>
    public static IEnumerable<string> WordsOf(string text)
    {
        var searchable = SearchTerms.Searchable(text.Normalize(NormalizationForm.FormKC)).ToLowerInvariant();
        foreach (var token in Whitespace().Split(searchable))
        {
            var word = Trim(token);
            if (word.Length == 0 || !word.Any(char.IsLetterOrDigit))
                continue;
            if (StopWords.Contains(word) || (word.Length < 2 && !word.Any(char.IsDigit)))
                continue;
            yield return word;
        }
    }

    /// <summary>The word's search prefix: a plural or verb ending cut from a word of letters, keeping at least <see cref="MinStem"/>.</summary>
    public static string Stem(string word)
    {
        if (word.Length <= MinStem || !word.All(char.IsLetter))
            return word;
        foreach (var (suffix, keep) in Suffixes)
        {
            if (!word.EndsWith(suffix, StringComparison.Ordinal))
                continue;
            var stem = word[..^suffix.Length] + keep;
            if (stem.Length < MinStem)
                continue;
            // "s" ends plurals, but not "status", "process" or "analysis".
            if (suffix == "s" && (stem.EndsWith('s') || stem.EndsWith('u') || stem.EndsWith('i')))
                continue;
            return stem;
        }
        return word;
    }

    /// <summary>
    /// Whether <paramref name="text"/> (lower-cased, as <see cref="WordsOf"/> leaves words) has a word starting with
    /// <paramref name="stem"/>: at the start of the text or after a character that is no letter or digit.
    /// </summary>
    public static bool Mentions(string text, string stem)
    {
        if (stem.Length == 0)
            return false;
        for (var at = text.IndexOf(stem, StringComparison.Ordinal); at >= 0; at = text.IndexOf(stem, at + 1, StringComparison.Ordinal))
        {
            if (at == 0 || !char.IsLetterOrDigit(text[at - 1]))
                return true;
        }
        return false;
    }

    /// <summary>Text as <see cref="Mentions"/> reads it: C2 NFKC and lower-cased.</summary>
    public static string Comparable(string text) =>
        SearchTerms.Searchable(text.Normalize(NormalizationForm.FormKC)).ToLowerInvariant();

    private static string Trim(string token)
    {
        int start = 0, end = token.Length;
        while (start < end && !char.IsLetterOrDigit(token[start]))
            start++;
        while (end > start && !char.IsLetterOrDigit(token[end - 1]))
            end--;
        return token[start..end];
    }

    /// <summary>Longest first; what replaces each (policies → polic, so both "policy" and "policies" match).</summary>
    private static readonly (string Suffix, string Keep)[] Suffixes =
    [
        ("ations", ""), ("ation", ""), ("ings", ""), ("ing", ""), ("ies", ""), ("ied", ""), ("ses", "s"), ("xes", "x"),
        ("ches", "ch"), ("shes", "sh"), ("ed", ""), ("s", "")
    ];

    [GeneratedRegex(TextNormalization.WhitespaceClass + "+")]
    private static partial Regex Whitespace();

    /// <summary>Words a question has whatever it asks about.</summary>
    public static readonly IReadOnlySet<string> StopWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "a", "about", "above", "after", "again", "against", "all", "also", "am", "an", "and", "any", "are", "as", "at", "be",
        "because", "been", "before", "being", "below", "between", "both", "but", "by", "can", "could", "did", "do", "does",
        "doing", "done", "down", "during", "each", "either", "else", "ever", "every", "few", "find", "for", "from", "further",
        "get", "gets", "give", "go", "goes", "got", "had", "has", "have", "having", "he", "her", "here", "hers", "him", "his",
        "how", "i", "if", "in", "into", "is", "it", "its", "itself", "just", "know", "let", "like", "me", "might", "mine",
        "more", "most", "much", "must", "my", "no", "nor", "not", "now", "of", "off", "on", "once", "one", "only", "or",
        "other", "our", "ours", "out", "over", "own", "please", "same", "say", "says", "shall", "she", "should", "show",
        "so", "some", "such", "tell", "than", "that", "the", "their", "theirs", "them", "then", "there", "these", "they",
        "this", "those", "through", "to", "too", "under", "until", "up", "us", "very", "was", "we", "were", "what",
        "whats", "what's", "when", "where", "which", "while", "who", "whom", "whose", "why", "will", "with", "would", "yes",
        "you", "your", "yours", "anything", "something", "everything", "thing", "things", "anyone", "someone", "there's",
        "it's", "i'm", "we're", "don't", "doesn't", "isn't", "aren't", "can't", "explain", "describe", "summarize",
        "summarise", "list", "need", "want", "use", "used", "using", "many"
    };
}
