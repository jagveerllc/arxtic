using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Search;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>Search terms, snippets, and the import helpers' naming rules.</summary>
public class SearchTextTests
{
    [Theory]
    [InlineData("Pricing", "'Pricing':*")]
    [InlineData("acme  pricing\ttable", "'acme' & 'pricing' & 'table':*")]
    [InlineData("v0.3.0 3.5 report.pdf", "'v0.3.0' & '3.5' & 'report.pdf':*")]
    [InlineData("foo@x.com example.com", "'foo@x.com' & 'example.com':*")]
    [InlineData("हिन्दी", "'हिन्दी':*")]
    [InlineData("a&b|!c <-> d:*", "'a&b|!c' & 'd:*':*")]
    [InlineData("O'Brien back\\slash", "'O''Brien' & 'back\\\\slash':*")]
    [InlineData("'); DROP TABLE documents; --", "'DROP' & 'TABLE' & 'documents;':*")]
    [InlineData("pricing PRICING", "'pricing':*")]
    [InlineData("<details> x<y>z", "'details' & 'x' & 'y' & 'z':*")]
    public void Terms_AreWhitespaceSeparated_QuotedLiterals_TheLastAPrefix(string query, string tsQuery) =>
        SearchTerms.Parse(query).ToTsQuery().Should().Be(tsQuery);

    [Fact]
    public void Terms_AreNfkcNormalized_AsTheDocumentsTextIs()
    {
        SearchTerms.Parse("cafe\u0301").Words.Should().Equal("caf\u00e9");
        SearchTerms.Parse("\uFB01le").Words.Should().Equal(new[] { "file" }, "the fi ligature is a compatibility character");
    }

    [Fact]
    public void Terms_AreCapped_AndPunctuationAloneIsEmpty()
    {
        SearchTerms.Parse(string.Join(' ', Enumerable.Range(0, 30).Select(i => $"w{i}"))).Words.Should().HaveCount(SearchTerms.MaxWords);
        SearchTerms.Parse("& | ! :* ' ( )").IsEmpty.Should().BeTrue();
        SearchTerms.Parse("\u00A0\u3000\u2028").IsEmpty.Should().BeTrue("C2 whitespace only");
    }

    [Fact]
    public void Snippets_EncodeEverything_ButTheMarks()
    {
        var headline = $"<script>x</script> {SearchSnippet.Start}Price{SearchSnippet.Stop} & \"quote\"";

        SearchSnippet.ToHtml(headline).Should().Be("&lt;script&gt;x&lt;/script&gt; <mark>Price</mark> &amp; &quot;quote&quot;");
    }

    [Fact]
    public void Snippets_StayBalanced_WhenTheTextHoldsAMarker()
    {
        var s = SearchSnippet.Start;
        var e = SearchSnippet.Stop;

        SearchSnippet.ToHtml($"{e}a {s}b{s} c").Should().Be("a <mark>b c</mark>");
        SearchSnippet.ToHtml(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("brief.md", null, CollabFormat.Markdown)]
    [InlineData("brief.HTM", null, CollabFormat.Html)]
    [InlineData("brief", "text/x-markdown", CollabFormat.Markdown)]
    [InlineData("brief.pdf", "text/html", null)]
    [InlineData("brief", "application/pdf", null)]
    [InlineData("brief.DOCX", "text/html", CollabFormat.Docx)]
    [InlineData("brief", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", CollabFormat.Docx)]
    public void Import_FormatComesFromTheExtensionThenTheType(string name, string? type, CollabFormat? expected) =>
        ImportDocumentCommandHandler.FormatOf(name, type).Should().Be(expected);

    [Fact]
    public void Import_TitleIsTheFileName()
    {
        ImportDocumentCommandHandler.TitleFrom("Q3 plan.md").Should().Be("Q3 plan");
        ImportDocumentCommandHandler.TitleFrom(".md").Should().Be("Imported document");
        ImportDocumentCommandHandler.TitleFrom(new string('t', 250) + ".md").Should().HaveLength(200);
        var emoji = ImportDocumentCommandHandler.TitleFrom(new string('t', 199) + "\U0001F600 more.md");
        emoji.Should().Be(new string('t', 199), "the title is never cut inside a surrogate pair");
        Arxtic.Tests.Files.FileTypesTests.IsValidUtf16(emoji).Should().BeTrue();
    }

    [Fact]
    public void ARefusalReason_IsNeverCutInsideASurrogatePair()
    {
        var problem = new CollabRequestException(CollabErrorKind.InvalidRequest, 422, new string('r', 299) + "\U0001F600 tail").ToProblem();

        Arxtic.Tests.Files.FileTypesTests.IsValidUtf16(problem.Message).Should().BeTrue();
        problem.Message.Should().EndWith(new string('r', 299) + "…");
    }
}
