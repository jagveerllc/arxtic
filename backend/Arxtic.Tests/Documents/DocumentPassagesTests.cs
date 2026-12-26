using Arxtic.Application.Documents.Search;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>How a document is cut into passages to embed (CONTRACTS C43.5).</summary>
public sealed class DocumentPassagesTests
{
    private static DocumentText Document(string title, params (string Type, string Text)[] blocks) => new(
        Guid.NewGuid(), Guid.NewGuid(), title, DateTime.UtcNow, blocks.Select((b, i) => new TextBlock($"b{i}", b.Type, b.Text, b.Text)).ToList());

    private static string Long(char c, int length = 900) => new(c, length);

    [Fact]
    public void NeighbouringBlocks_ShareAPassage_UntilItIsFull()
    {
        var passages = DocumentPassages.Split(Document("Notes", ("paragraph", Long('a')), ("paragraph", "short"), ("paragraph", Long('b')), ("paragraph", "end")));

        passages.Select(p => string.Join(',', p.Blocks)).Should().Equal("b0,b1", "b2,b3");
        passages[0].Text.Should().Be($"{Long('a')}\nshort");
    }

    [Fact]
    public void AHeading_BeginsAPassage_AndStaysWithWhatItIsAbout()
    {
        var passages = DocumentPassages.Split(Document("Notes",
            ("heading", "Plans"), ("paragraph", "Two plans."), ("heading", "Starter"), ("paragraph", Long('a')), ("heading", "Refunds"), ("paragraph", Long('b', 3000))));

        passages.Select(p => string.Join(',', p.Blocks)).Should().Equal(
            ["b0,b1,b2,b3", "b4,b5"], "a few words before a heading aren't a passage, and a long block doesn't leave its heading behind");
    }

    [Fact]
    public void AVeryLongBlock_IsReadInPart_AndAnEmptyDocumentIsItsTitle()
    {
        DocumentPassages.Split(Document("Notes", ("codeBlock", Long('a', 20_000)))).Should().ContainSingle()
            .Which.Text.Should().HaveLength(DocumentPassages.MaxBlockChars);

        var empty = DocumentPassages.Split(Document("Holiday calendar")).Should().ContainSingle().Subject;
        empty.Text.Should().Be("Holiday calendar");
        empty.Blocks.Should().BeEmpty();
    }

    [Fact]
    public void TheHash_ChangesWithTheTextAndTheTitle_AndWithNothingElse()
    {
        string Hash(DocumentText document) => DocumentPassages.Split(document).Single().Hash;
        var known = Hash(Document("Pricing", ("paragraph", "Starter is $12")));

        Hash(Document("Pricing", ("listItem", "Starter is $12"))).Should().Be(known);
        Hash(Document("Pricing", ("paragraph", "Starter is $15"))).Should().NotBe(known);
        Hash(Document("Prices", ("paragraph", "Starter is $12"))).Should().NotBe(known);
    }

    [Fact]
    public void ADocument_HasAtMost500Passages() =>
        DocumentPassages.Split(Document("Log", Enumerable.Repeat(("paragraph", Long('a', 1600)), 600).ToArray())).Should().HaveCount(DocumentPassages.Max);
}
