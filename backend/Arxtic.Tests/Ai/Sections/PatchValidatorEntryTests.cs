using Arxtic.Application.Ai.Sections;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;
using static Arxtic.Tests.Ai.Sections.SectionTestData;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>
/// CONTRACTS C8, rule 8: in a feed the title, the date and the text of an entry are lines of their own, and a quote of one
/// supports the entry's title and date. Every other number still needs a quote that has it.
/// </summary>
public class PatchValidatorEntryTests
{
    private const string Feed = """
        <rss version="2.0"><channel><title>Harbor news</title><description>From the team.</description>
        <item><title>Harbor 3.16.0 alpha 3 is now available</title><link>https://harbor.example/3160a3</link><pubDate>Tue, 15 Dec 2026 00:00:00 GMT</pubDate>
          <description>Try the new fallback operator. It starts 40% faster.</description></item>
        <item><title>A stable interface for plugins</title><link>https://harbor.example/plugins</link><pubDate>Mon, 14 Dec 2026 09:30:00 GMT</pubDate></item>
        <item><title>Harbor 3.15.3 and 3.14.11 are out</title><link>https://harbor.example/3153</link><pubDate>Tue, 08 Dec 2026 00:00:00 GMT</pubDate>
          <description>Get your bug fixes.</description></item>
        <item><title>Monthly notes</title><link>https://harbor.example/notes-11</link><pubDate>Sun, 01 Nov 2026 00:00:00 GMT</pubDate><description>What we did in autumn.</description></item>
        <item><title>Monthly notes</title><link>https://harbor.example/notes-10</link><pubDate>Thu, 01 Oct 2026 00:00:00 GMT</pubDate><description>What we did in summer.</description></item>
        <item><title>Undated words about the harbor</title><link>https://harbor.example/undated</link><description>Nothing else is known.</description></item>
        </channel></rss>
        """;

    private const string Alpha = "Try the new fallback operator.";
    private const string Plugins = "## A stable interface for plugins";
    private const string Fixes = "Get your bug fixes.";

    private readonly PatchValidator _validator = new(Options.Create(new PatchValidatorOptions()));

    /// <summary>What a model wrote for a real feed: one quote for each post, and never the line with its date.</summary>
    [Fact]
    public void AListOfPosts_WithAQuoteFromEach_IsOk()
    {
        const string markdown = """
            - [Harbor 3.16.0 alpha 3 is now available](https://harbor.example/3160a3) (15 December 2026): Brings the new fallback operator.
            - [A stable interface for plugins](https://harbor.example/plugins) (14 December 2026)
            - [Harbor 3.15.3 and 3.14.11 are out](https://harbor.example/3153) (8 December 2026): Bug fixes.
            """;

        var edit = Validate(markdown, Alpha, Plugins, Fixes);

        edit.Reasons.Should().BeEmpty();
        edit.Verdict.Should().Be(EditVerdict.Ok);
    }

    [Theory]
    [InlineData("The alpha came on 2026-12-15.")]
    [InlineData("The alpha came on 2026-12-15 00:00 UTC.")]
    [InlineData("The alpha came on 15.12.2026.")]
    [InlineData("The alpha came on 12/15/2026.")]
    [InlineData("The alpha came on the 15th of December 2026.")]
    [InlineData("The alpha came on December 15th, 2026.")]
    [InlineData("**Dec 15**: the alpha.")]
    [InlineData("Die Alpha kam am 15. Dezember 2026.")]
    [InlineData("La alfa salió el 15 de diciembre de 2026.")]
    [InlineData("L'alpha est sortie le 15 décembre.")]
    [InlineData("The alpha came in December 2026.")]
    [InlineData("| Alpha | 15 Dec 2026 |")]
    public void TheDateOfAQuotedPost_NeedsNoQuote(string markdown) =>
        Validate(markdown, Alpha).Reasons.Should().BeEmpty();

    [Theory]
    [InlineData("The alpha came on 16 December 2026.", "another day")]
    [InlineData("The alpha came on 15 November 2026.", "another month")]
    [InlineData("The alpha came on 15 December 2025.", "another year")]
    [InlineData("The alpha came on 2026-12-15 10:45.", "another time")]
    [InlineData("The alpha came on 8 December 2026.", "the date of a post nobody quoted")]
    [InlineData("The alpha has 15 changes.", "a number that only equals the day")]
    [InlineData("The alpha changed 12 modules.", "a number that only equals the month")]
    [InlineData("In December 15 packages moved.", "a count after the month")]
    [InlineData("It grew in December 15%.", "a share after the month")]
    [InlineData("It needs 2026 MB.", "a number that only equals the year")]
    [InlineData("It starts 40% faster.", "a figure of the same post that wasn't quoted")]
    [InlineData("It fixes 27 bugs.", "a number the feed doesn't have")]
    [InlineData("Harbor 3.16.0 is coming.", "a part of the title, which isn't the title")]
    [InlineData("It follows Harbor 3.15.3 and 3.14.11 are out.", "the title of a post nobody quoted")]
    public void AnyOtherNumber_StaysUnsupported(string markdown, string because) =>
        Validate(markdown, Alpha).Reasons.Should().Equal([EditReason.UnsupportedNumber], because);

    [Fact]
    public void AQuoteThatDoesNotSayWhichPost_GivesNoDate()
    {
        Validate("Monthly notes, 1 November 2026.", "## Monthly notes").Reasons.Should().Equal(EditReason.UnsupportedNumber);
        Validate("Monthly notes, 1 November 2026.", "What we did in autumn.").Reasons.Should().BeEmpty();
        Validate("Undated words, 1 October 2026.", "Nothing else is known.").Reasons.Should().Equal([EditReason.UnsupportedNumber], "the post above it has that date");
    }

    [Fact]
    public void AVerbThatIsAlsoAMonth_IsNoDate()
    {
        const string feed = "## Notes\n*2026-05-03 08:00 UTC*\nWhat we did in spring.\n";

        Validate("The notes of 3 May.", feed, ["What we did in spring."]).Reasons.Should().BeEmpty();
        Validate("Of the changes, 3 may need a restart.", feed, ["What we did in spring."]).Reasons.Should().Equal(EditReason.UnsupportedNumber);
    }

    [Theory]
    [InlineData("Harbor 3.16.0 alpha 3 is now available (3 December 2026)")]
    [InlineData("It costs $15 December 2026.")]
    [InlineData("It reached >15 December 2026.")]
    [InlineData("It reached >  15 December 2026.")]
    [InlineData("It costs $\u00a015 December 2026.")]
    [InlineData("It costs $\t **15 December 2026**.")]
    [InlineData("It reached ~15 December 2026.")]
    public void WrongDaysAndModifiedNumbers_NeedTheirOwnSupport(string markdown) =>
        Validate(markdown, Alpha).Verdict.Should().NotBe(EditVerdict.Ok);

    [Theory]
    [InlineData("08-05", "5 out of every deployment")]
    [InlineData("08-05", "They ruled 5 out.")]
    [InlineData("10-07", "We have 7 here!")]
    [InlineData("03-03", "When will the 3 march?")]
    [InlineData("10-07", "7 here remained unaffected")]
    [InlineData("03-03", "3 march into production")]
    public void OrdinaryWords_AreNotDates(string date, string markdown) =>
        Validate(markdown, $"## Notes\n*2026-{date} 08:00 UTC*\nOur release notes.\n", ["Our release notes."]).Reasons
            .Should().Equal(EditReason.UnsupportedNumber);

    [Fact]
    public void AFeedItemWithoutALink_DoesNotIncludeAnUndatedNeighbor() =>
        Validate("A release on 3 May.", "## Notes\n*2026-05-03 08:00 UTC*\nFirst release.\n## Other\nOut in spring.", ["Out in spring."])
            .Reasons.Should().Equal(EditReason.UnsupportedNumber);

    [Fact]
    public void AQuoteThatIsNotInTheFeed_GivesNoDate() =>
        Validate("The alpha came on 15 December 2026.", "Try the older fallback operator.").Reasons
            .Should().Equal(EditReason.CitationNotFound, EditReason.UnsupportedNumber);

    /// <summary>A release's notes have headings of their own, as GitHub writes them.</summary>
    [Fact]
    public void ReleaseNotes_AreOneEntry_WithTheirHeadings()
    {
        const string releases = """
            # Releases of harbor/harbor

            ## v2.4.0
            *2026-10-28 08:00 UTC*
            ## What's changed
            * The queue drains before a stop
            * Uses 30 workers
            Link: https://harbor.example/v2.4.0

            ## v2.3.9
            *2026-10-02 08:00 UTC*
            * One fix for old clients
            """;

        Validate("**v2.4.0** (Oct 28, 2026): the queue drains.", releases, ["The queue drains before a stop"]).Reasons.Should().BeEmpty();
        Validate("**v2.4.0** (Oct 28, 2026): 30 workers.", releases, ["The queue drains before a stop"]).Reasons.Should().Equal(EditReason.UnsupportedNumber);
        Validate("**v2.4.0** (Oct 28, 2026)", releases, ["One fix for old clients"]).Reasons.Should().Equal(EditReason.UnsupportedNumber);
    }

    private ValidatedEdit Validate(string markdown, params string[] quotes) =>
        Validate(markdown, RssConnector.Normalize(Feed, null, 10).Text, quotes);

    private ValidatedEdit Validate(string markdown, string text, string[] quotes)
    {
        var context = Context(blocks: [Block("b1", "paragraph", "Nothing yet.")], source: Source(text, null));
        return _validator.Validate(Patch(Replace("b1", markdown, [.. quotes.Select(q => Cite(q))])), context).Edits.Single();
    }
}
