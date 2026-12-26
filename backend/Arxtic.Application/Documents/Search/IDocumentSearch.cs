using System.Text;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// What to look for: the query's whitespace-separated terms, all of which must match, the last one also as a prefix,
/// so results follow typing. Each term goes to PostgreSQL as one quoted <c>tsquery</c> literal, so the server's
/// parser tokenizes it exactly as it tokenized the documents: <c>v0.3.0</c>, <c>3.5</c>, <c>report.pdf</c> and
/// <c>ada@example.com</c> stay whole, and scripts with combining marks (Devanagari, Thai, Arabic with diacritics)
/// split the same way on both sides. Operators inside a term (<c>&amp; | ! &lt;-&gt; :*</c>) are just text.
/// </summary>
public sealed record SearchTerms(IReadOnlyList<string> Words)
{
    public const int MaxWords = 10;

    /// <summary>The C2 whitespace class (never <c>\s</c>, which differs between platforms).</summary>
    private static readonly char[] Whitespace =
    [
        '\t', '\n', '\v', '\f', '\r', ' ', '\u0085', '\u00A0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004',
        '\u2005', '\u2006', '\u2007', '\u2008', '\u2009', '\u200A', '\u2028', '\u2029', '\u202F', '\u205F', '\u3000', '\uFEFF'
    ];

    /// <summary>
    /// The terms of <paramref name="query"/>: NFKC-normalized as the documents' text is (C2), <c>&lt;</c> and
    /// <c>&gt;</c> made spaces as in the stored search vector (<see cref="Searchable"/>), split on whitespace, without
    /// terms that hold no letter or digit (punctuation alone matches nothing), first occurrence of each.
    /// </summary>
    public static SearchTerms Parse(string? query) => new(
        Searchable((query ?? string.Empty).Normalize(NormalizationForm.FormKC))
            .Split(Whitespace, StringSplitOptions.RemoveEmptyEntries)
            .Where(term => term.Any(char.IsLetterOrDigit))
            .DistinctBy(term => term.ToLowerInvariant())
            .Take(MaxWords)
            .ToList());

    /// <summary>
    /// Text as it is indexed: PostgreSQL's parser reads <c>&lt;…&gt;</c> as an HTML tag and drops
    /// it, so the collab service turns both characters into spaces before <c>to_tsvector</c>, and so does every query.
    /// In SQL that is <c>translate(text, '&lt;&gt;', '  ')</c>.
    /// </summary>
    public static string Searchable(string text) => text.Replace('<', ' ').Replace('>', ' ');

    public bool IsEmpty => Words.Count == 0;

    /// <summary>
    /// A PostgreSQL <c>tsquery</c> for <c>to_tsquery('simple', …)</c>: <c>'v0.3.0' &amp; 'report.pdf':*</c>. Each term
    /// is a quoted literal (<c>'</c> doubled, <c>\</c> escaped), so nothing in it is read as an operator.
    /// </summary>
    public string ToTsQuery() =>
        string.Join(" & ", Words.Select((word, i) => Literal(word) + (i == Words.Count - 1 ? ":*" : "")));

    private static string Literal(string term) => "'" + term.Replace("\\", "\\\\").Replace("'", "''") + "'";
}

/// <summary>A match: <see cref="Headline"/> is the text excerpt with <see cref="SearchSnippet"/>'s markers around hits.</summary>
public sealed record SearchMatch(Guid DocumentId, Guid ProjectId, string Title, string Headline, DateTime UpdatedAt);

/// <summary>
/// Which documents a search reads: a workspace's outside the trash, one project's when set, without the
/// <paramref name="Hidden"/> ones (the restricted documents the reader has no access to).
/// </summary>
public sealed record SearchScope(Guid WorkspaceId, Guid? ProjectId, IReadOnlyCollection<Guid> Hidden)
{
    /// <summary>Only the documents this person was the last to edit.</summary>
    public Guid? EditedBy { get; init; }

    /// <summary>Only the documents edited at this time or later.</summary>
    public DateTime? EditedAfter { get; init; }

    /// <summary>Only these documents.</summary>
    public IReadOnlyCollection<Guid>? Only { get; init; }

    /// <summary>Who is looking. A search by meaning is charged to them.</summary>
    public Guid? Reader { get; init; }
}

/// <summary>Full-text search over the documents' projections, with titles weighted highest.</summary>
public interface IDocumentSearch
{
    /// <summary>
    /// The documents of <paramref name="scope"/> matching every term in the title or text, best first, at most
    /// <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<SearchMatch>> SearchAsync(
        SearchScope scope, SearchTerms terms, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// For each of <paramref name="words"/> (lower-case), the word in the documents of <paramref name="scope"/> that is
    /// spelled most like it, itself when it is there: one letter apart for a word of up to five letters, two for a longer
    /// one; of equals the one in more documents. A word with nothing close is left out.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> ClosestWordsAsync(
        SearchScope scope, IReadOnlyCollection<string> words, CancellationToken cancellationToken = default);
}
