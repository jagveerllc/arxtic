using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arxtic.Application.Ai.Sections;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>
/// <see cref="VisibleText"/> against the document's own parser (CONTRACTS C8, <c>LargeDeletion</c>): over
/// <c>Fixtures/visible-text-corpus.json</c>, Markdown samples whose words are all unique with the text doc-core shows
/// for each (random samples from two seeds, and character references to Markdown's structural characters in every
/// construct), it never counts a word as kept that doc-core doesn't show. (It may count fewer: that errs toward a large
/// deletion, the safe direction.) Regenerate the corpus with <c>node Fixtures/make-visible-text-corpus.mjs
/// packages/doc-core</c> when doc-core's Markdown changes.
/// </summary>
public partial class VisibleTextCorpusTests
{
    private sealed record Sample(string Md, string Shown);

    private static readonly IReadOnlyList<Sample> Corpus = JsonSerializer.Deserialize<List<Sample>>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "visible-text-corpus.json")),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public void TheCorpus_CoversTheDialect()
    {
        Corpus.Should().HaveCountGreaterThanOrEqualTo(2000);
        Corpus.Should().Contain(s => s.Md.Contains("&#93;", StringComparison.Ordinal) && s.Md.Contains("]: ", StringComparison.Ordinal));
        Corpus.Should().Contain(s => s.Md.Contains("&#124;", StringComparison.Ordinal) && s.Md.Contains("|---|", StringComparison.Ordinal));
        Corpus.Should().Contain(s => s.Md.Contains("]: ", StringComparison.Ordinal) && s.Md.Contains("\n- ", StringComparison.Ordinal));
        Corpus.Should().Contain(s => s.Md.Contains("|---|", StringComparison.Ordinal));
        Corpus.Should().Contain(s => s.Md.Contains("&#x41;", StringComparison.Ordinal));
    }

    [Fact]
    public void VisibleText_NeverKeepsAWordTheDocumentHides()
    {
        var hidden = new List<string>();
        foreach (var sample in Corpus)
        {
            var shown = Count(sample.Shown);
            var extra = Count(VisibleText.Of(sample.Md)).Where(w => GeneratedWord().IsMatch(w.Key) && w.Value > shown.GetValueOrDefault(w.Key)).Select(w => w.Key).ToList();
            if (extra.Count > 0)
                hidden.Add($"{string.Join(", ", extra)} in {JsonSerializer.Serialize(sample.Md)}");
        }

        hidden.Should().BeEmpty("these words are counted as kept, but doc-core doesn't show them");
    }

    private static Dictionary<string, int> Count(string text) =>
        Word().Matches(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()).GroupBy(m => m.Value).ToDictionary(g => g.Key, g => g.Count());

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex("^w[a-z]+$")]
    private static partial Regex GeneratedWord();
}
