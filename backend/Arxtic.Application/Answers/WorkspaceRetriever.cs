using Arxtic.Application.Documents.Search;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Answers;

/// <summary>A block chosen for the prompt: its key (<c>b1</c>, <c>b2</c>…, across the whole prompt) and its place in the document.</summary>
public sealed record RetrievedBlock(string Key, TextBlock Block, int Index);

/// <summary>A document whose passages a question reads: its key (<c>d1</c>…), project name and chosen blocks in document order.</summary>
public sealed record RetrievedDocument(string Key, DocumentText Document, string? ProjectName, IReadOnlyList<RetrievedBlock> Blocks);

/// <summary>What a question found: its terms, the documents with their passages (best first) and how many documents matched.</summary>
public sealed record WorkspaceMaterial(QuestionTerms Terms, IReadOnlyList<RetrievedDocument> Documents, int Matched)
{
    public static WorkspaceMaterial Empty(QuestionTerms terms) => new(terms, [], 0);

    /// <summary>The block a key names, with its document.</summary>
    public (RetrievedDocument Document, RetrievedBlock Block)? Block(string key)
    {
        foreach (var document in Documents)
        {
            foreach (var block in document.Blocks)
            {
                if (block.Key == key)
                    return (document, block);
            }
        }
        return null;
    }

    public RetrievedDocument? Document(string key) => Documents.FirstOrDefault(d => d.Key == key);
}

/// <summary>
/// Finds what a question to the workspace reads (CONTRACTS C49.2), without asking the model:
/// <list type="number">
/// <item><b>Candidates.</b> Full-text search (<see cref="IAnswerCorpus.SearchAsync"/>) for all the question's words, then
/// for each word's stem alone, so documents matching only some words are found too. A document's score adds each
/// word's weight (rarer words weigh more: fewer hits) by where it ranked; matching every word adds more, and so does
/// saying something like the question (<see cref="IAnswerCorpus.RelatedAsync"/>). The best <c>Answers:MaxDocuments</c>
/// are read from their projections.</item>
/// <item><b>Passages.</b> Each block scores by the words it mentions and how close its passage is in meaning; a block's
/// heading comes with it, and a short document comes whole. Each document's best block first, then the best of the
/// rest, while they fit <c>Answers:PassageTokenBudget</c> (a document's best block comes with the block after it).</item>
/// </list>
/// </summary>
public sealed class WorkspaceRetriever(IAnswerCorpus corpus, IOptions<AnswersOptions> options)
{
    /// <summary>Hits asked of each search.</summary>
    public const int SearchLimit = 25;

    /// <summary>The words of the all-words search (only its last word is a prefix, so stems aren't used there).</summary>
    public const int MaxAllWords = 6;

    /// <summary>The most of one block a prompt shows, in characters.</summary>
    public const int MaxBlockChars = 2000;

    /// <summary>Markup around each block, counted against the budget.</summary>
    private const int BlockOverhead = 60;

    /// <summary>A document this short comes whole with its best block.</summary>
    private const int ShortDocumentChars = 1200;

    public async Task<WorkspaceMaterial> RetrieveAsync(
        SearchScope scope, string question, string? earlier, int? maxChars, CancellationToken cancellationToken)
    {
        var terms = QuestionTerms.From(question, earlier);
        if (terms.IsEmpty)
            return WorkspaceMaterial.Empty(terms);

        var related = await corpus.RelatedAsync(scope, earlier is null ? question : $"{earlier}\n{question}", SearchLimit, cancellationToken);
        var (ranked, matched) = await CandidatesAsync(scope, terms, related, cancellationToken);
        if (ranked.Count == 0)
            return WorkspaceMaterial.Empty(terms);

        var documents = new List<(DocumentText Document, double Score)>();
        foreach (var (match, score) in ranked)
        {
            if (documents.Count == options.Value.MaxDocuments)
                break;
            if (await corpus.ReadAsync(match, cancellationToken) is { Blocks.Count: > 0 } document)
                documents.Add((document, score));
        }
        if (documents.Count == 0)
            return WorkspaceMaterial.Empty(terms) with { Matched = matched };

        var budget = maxChars ?? options.Value.PassageTokenBudget * 4;
        var chosen = Choose(terms, documents, Closeness(related), budget);
        var names = await corpus.ProjectNamesAsync(scope.WorkspaceId, cancellationToken);
        var result = new List<RetrievedDocument>();
        var blockNumber = 0;
        foreach (var (document, indexes) in chosen)
        {
            var blocks = indexes.Order().Select(i => new RetrievedBlock($"b{++blockNumber}", Cut(document.Blocks[i]), i)).ToList();
            result.Add(new RetrievedDocument($"d{result.Count + 1}", document, names.GetValueOrDefault(document.ProjectId), blocks));
        }
        return new WorkspaceMaterial(terms, result, matched);
    }

    /// <summary>The documents search found, best first, with their scores; and how many matched in all.</summary>
    internal async Task<(IReadOnlyList<(SearchMatch Match, double Score)> Ranked, int Matched)> CandidatesAsync(
        SearchScope scope, QuestionTerms terms, IReadOnlyList<RelatedDocument> related, CancellationToken cancellationToken)
    {
        var scores = new Dictionary<Guid, (SearchMatch Match, double Score)>();
        void Add(IReadOnlyList<SearchMatch> hits, double weight)
        {
            for (var i = 0; i < hits.Count; i++)
            {
                var gain = weight / (1 + 0.1 * i);
                scores[hits[i].DocumentId] = scores.TryGetValue(hits[i].DocumentId, out var known)
                    ? (known.Match, known.Score + gain)
                    : (hits[i], gain);
            }
        }

        if (terms.Words.Count > 1)
        {
            var all = new SearchTerms(terms.Words.Take(MaxAllWords).ToList());
            var hits = await corpus.SearchAsync(scope, all, SearchLimit, cancellationToken);
            Add(hits, 2 + terms.Words.Count);
        }
        foreach (var stem in terms.Stems.Distinct(StringComparer.Ordinal))
        {
            var hits = await corpus.SearchAsync(scope, new SearchTerms([stem]), SearchLimit, cancellationToken);
            Add(hits, Weight(hits.Count));
        }
        Add(related.Select(r => r.Match).ToList(), 2 + terms.Words.Count);
        var ranked = scores.Values
            .OrderByDescending(s => s.Score).ThenByDescending(s => s.Match.UpdatedAt).ThenBy(s => s.Match.DocumentId)
            .ToList();
        return (ranked, ranked.Count);
    }

    /// <summary>A word's weight from how many documents it found: one that is everywhere says little.</summary>
    internal static double Weight(int hits) => 1 + Math.Log2((double)SearchLimit / Math.Max(1, hits));

    /// <summary>How close in meaning each block's passage is to the question: 1 for the closest one of all.</summary>
    internal static IReadOnlyDictionary<(Guid Document, string Block), double> Closeness(IReadOnlyList<RelatedDocument> related)
    {
        var closeness = new Dictionary<(Guid, string), double>();
        var passages = related.SelectMany(r => r.Passages).ToList();
        if (passages.Count == 0)
            return closeness;
        var best = passages.Max(p => p.Score);
        foreach (var passage in passages)
        {
            foreach (var block in passage.Blocks)
                closeness[(passage.DocumentId, block)] = passage.Score / best;
        }
        return closeness;
    }

    /// <summary>The block indexes of each document to show, documents in rank order (those with none left out).</summary>
    internal static IReadOnlyList<(DocumentText Document, IReadOnlyList<int> Blocks)> Choose(
        QuestionTerms terms, IReadOnlyList<(DocumentText Document, double Score)> documents,
        IReadOnlyDictionary<(Guid Document, string Block), double> closeness, int budget)
    {
        var top = documents.Max(d => d.Score);
        var candidates = new List<Candidate>();
        for (var d = 0; d < documents.Count; d++)
        {
            var (document, score) = documents[d];
            var prior = top > 0 ? score / top : 0;
            for (var b = 0; b < document.Blocks.Count; b++)
                candidates.Add(new Candidate(d, b, Lexical(terms, document.Blocks[b]), closeness.GetValueOrDefault((document.Id, document.Blocks[b].Id)), prior));
        }
        var maxLexical = Math.Max(1e-9, candidates.Max(c => c.Lexical));
        foreach (var candidate in candidates)
            candidate.Priority = candidate.Lexical / maxLexical + candidate.Closeness + 0.3 * candidate.Prior;

        var chosen = documents.Select(_ => new SortedSet<int>()).ToList();
        var used = 0;
        bool Take(int d, int b)
        {
            var document = documents[d].Document;
            var wanted = new List<int> { b };
            if (Heading(document, b) is { } heading && heading != b)
                wanted.Add(heading);
            var added = wanted.Where(i => !chosen[d].Contains(i)).ToList();
            var cost = added.Sum(i => Cost(document.Blocks[i]));
            if (added.Count == 0)
                return true;
            if (used + cost > budget)
                return false;
            foreach (var i in added)
                chosen[d].Add(i);
            used += cost;
            return true;
        }

        // Each document's best block first (its first blocks when only its title matched), then the best of the rest.
        for (var d = 0; d < documents.Count; d++)
        {
            var document = documents[d].Document;
            var best = candidates.Where(c => c.Document == d).OrderByDescending(c => c.Priority).ThenBy(c => c.Block).First();
            if (!best.Matches)
                best = candidates.FirstOrDefault(c => c.Document == d && !document.Blocks[c.Block].IsHeading) ?? best;
            if (!Take(d, best.Block))
                continue;
            // The block after a match, under the same heading, often finishes its thought.
            var next = best.Block + 1;
            if (best.Matches && next < document.Blocks.Count && !document.Blocks[next].IsHeading)
                Take(d, next);
            var length = document.Blocks.Sum(Cost);
            if (length <= ShortDocumentChars)
            {
                for (var b = 0; b < document.Blocks.Count; b++)
                    Take(d, b);
            }
        }
        foreach (var candidate in candidates.Where(c => c.Matches).OrderByDescending(c => c.Priority)
                     .ThenBy(c => c.Document).ThenBy(c => c.Block))
        {
            if (used >= budget)
                break;
            Take(candidate.Document, candidate.Block);
        }

        return documents.Select((d, i) => (d.Document, (IReadOnlyList<int>)chosen[i].ToList())).Where(c => c.Item2.Count > 0).ToList();
    }

    /// <summary>A block's score from the question's words it mentions, more when it mentions several.</summary>
    internal static double Lexical(QuestionTerms terms, TextBlock block)
    {
        var text = QuestionTerms.Comparable(block.Text);
        var found = 0;
        var score = 0.0;
        for (var i = 0; i < terms.Stems.Count; i++)
        {
            if (QuestionTerms.Mentions(text, terms.Stems[i]))
            {
                found++;
                // Earlier words (the question's own, before a follow-up's earlier question) weigh a little more.
                score += 1.0 + 0.05 * (terms.Stems.Count - i);
            }
        }
        return found > 1 ? score * (1 + 0.25 * (found - 1)) : score;
    }

    /// <summary>The heading a block is under: the nearest heading before it, or itself.</summary>
    private static int? Heading(DocumentText document, int block)
    {
        for (var i = block; i >= 0; i--)
        {
            if (document.Blocks[i].IsHeading)
                return i;
        }
        return null;
    }

    private static int Cost(TextBlock block) => Math.Min(block.Markdown.Length, MaxBlockChars) + BlockOverhead;

    private static TextBlock Cut(TextBlock block) =>
        block.Markdown.Length <= MaxBlockChars ? block : block with { Markdown = CutText(block.Markdown, MaxBlockChars), Text = CutText(block.Text, MaxBlockChars) };

    private static string CutText(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end] + " …";
    }

    private sealed class Candidate(int document, int block, double lexical, double closeness, double prior)
    {
        public int Document { get; } = document;
        public int Block { get; } = block;
        public double Lexical { get; } = lexical;
        public double Closeness { get; } = closeness;
        public double Prior { get; } = prior;
        public bool Matches => Lexical > 0 || Closeness > 0;
        public double Priority { get; set; }
    }
}
