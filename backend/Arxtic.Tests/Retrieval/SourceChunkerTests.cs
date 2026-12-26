using Arxtic.Application.Retrieval;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Retrieval;

public class SourceChunkerTests
{
    [Fact]
    public void Chunks_TileTheText_InOrder()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i}: " + new string('x', 150)));

        var chunks = SourceChunker.Split(text, chunkTokens: 100);

        chunks.Should().HaveCountGreaterThan(1);
        string.Concat(chunks.Select(c => c.Text)).Should().Be(text);
        chunks.Select(c => c.Index).Should().Equal(Enumerable.Range(0, chunks.Count));
        foreach (var chunk in chunks)
            text.Substring(chunk.Start, chunk.Length).Should().Be(chunk.Text);
    }

    [Fact]
    public void WholeParagraphs_AreKept_WhileTheyFit()
    {
        var a = "Alpha line one.\nAlpha line two.\n\n";
        var b = "Beta line one.\nBeta line two.\n\n";
        var c = "Gamma line one.\nGamma line two.";

        var chunks = SourceChunker.Split(a + b + c, chunkTokens: 18); // 72 characters: two paragraphs, not three

        chunks.Select(x => x.Text).Should().Equal(a + b, c);
    }

    [Fact]
    public void ALongParagraph_IsSplitAtLines_NeverInsideOne()
    {
        var lines = Enumerable.Range(1, 30).Select(i => $"Line {i:00} of one long paragraph with no blank lines.\n").ToList();
        var text = string.Concat(lines);

        var chunks = SourceChunker.Split(text, chunkTokens: 50);

        chunks.Should().HaveCountGreaterThan(1);
        foreach (var chunk in chunks)
        {
            chunk.Text.Should().EndWith("\n");
            chunk.Length.Should().BeLessThanOrEqualTo(200);
        }
        string.Concat(chunks.Select(c => c.Text)).Should().Be(text);
    }

    [Fact]
    public void ALineLongerThanFourChunks_IsSplitAtSpaces()
    {
        var text = string.Join(' ', Enumerable.Range(1, 600).Select(i => $"word{i}")); // one line, about 4,700 characters

        var chunks = SourceChunker.Split(text, chunkTokens: 100);

        chunks.Should().HaveCountGreaterThan(10);
        chunks.Should().OnlyContain(c => c.Length <= 400);
        chunks.Take(chunks.Count - 1).Should().OnlyContain(c => c.Text.EndsWith(' '));
        string.Concat(chunks.Select(c => c.Text)).Should().Be(text);
    }

    [Fact]
    public void LeadingBlankLines_JoinTheFirstChunk_AndBlankTextHasNone()
    {
        SourceChunker.Split("   \n\n\t\n", 100).Should().BeEmpty();
        SourceChunker.Split("", 100).Should().BeEmpty();

        var chunks = SourceChunker.Split("\n\n\nHello there.\n", 100);

        chunks.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Start = 0, Text = "\n\n\nHello there.\n" });
        chunks[0].Input.Should().Be("Hello there.");
        chunks[0].TokenEstimate.Should().Be(4);
    }

    [Fact]
    public void TheSectionQuery_IsTitleInstructionAndText_CutAtAWord()
    {
        RetrievalQuery.ForSection("Pricing", "Table of plans", ["| Starter | $12 |", " ", "Pro"])
            .Should().Be("Pricing\nTable of plans\n| Starter | $12 |\nPro");

        var cut = RetrievalQuery.ForSection("Title", string.Join(' ', Enumerable.Repeat("instruction", 400)), []);
        cut.Length.Should().BeLessThanOrEqualTo(RetrievalQuery.MaxChars);
        cut.Should().EndWith("instruction");
        RetrievalQuery.Cut("   ").Should().BeNull();
    }
}
