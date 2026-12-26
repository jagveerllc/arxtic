using Arxtic.Application.Connectors;
using System.Text;
using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// What <see cref="WebPageExtractor"/> keeps and drops on saved pages (Connectors/Fixtures/WebPages, modelled on
/// real page types), and that markup which changes on every load doesn't change the content hash.
/// </summary>
public class WebPageExtractorTests
{
    private static readonly Uri PageUri = new("https://www.example.com/page");

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "WebPages", name));

    private static string Extract(string fixture, string? selector = null) =>
        SourceText.Clean(WebPageExtractor.Extract(Fixture(fixture), PageUri, selector));

    [Fact]
    public void BlogArticle_KeepsTheArticleAndItsCode_AndDropsTheChrome()
    {
        var text = Extract("blog-article.html");

        text.Should().StartWith("# Why we moved our queue to Postgres");
        text.Should().Contain("For three years our background jobs ran on a dedicated message broker.");
        text.Should().Contain("`SELECT ... FOR UPDATE SKIP LOCKED`");
        text.Should().Contain("```").And.Contain("CREATE TABLE jobs (\n  id uuid PRIMARY KEY,");
        text.Should().Contain("## What we gave up");
        text.Should().NotContainAny("cookies", "Careers", "All rights reserved", "__CONFIG__", "font-family", "pixel.gif",
            "hero-queue.png", "Write a comment", "Related posts");
    }

    [Fact]
    public void PricingPage_KeepsEveryPlanAndPrice()
    {
        var text = Extract("pricing-cards.html");

        text.Should().ContainAll("$0 / month", "$20 / user / month", "Contact sales", "99.99% uptime SLA", "Can I change plans later?");
        text.Should().NotContainAny("Log in", "dataLayer", "Terms");
    }

    [Fact]
    public void PricingPage_WithASelector_KeepsOnlyThePlans()
    {
        var text = Extract("pricing-cards.html", "#plans");

        text.Should().ContainAll("## Free", "$0 / month", "## Pro", "Most popular", "## Enterprise", "Dedicated support");
        text.Should().Contain("[Try Pro](https://www.example.com/signup?plan=pro)");
        text.Should().NotContainAny("Frequently asked questions", "Simple pricing for every team", "Cloudly");
    }

    [Fact]
    public void Changelog_KeepsVersionsSectionsAndLinks()
    {
        var text = Extract("changelog.html");

        text.Should().ContainAll("## 2.4.0 — 2026-10-28", "### Security", "CVE-2026-1234", "## 2.3.0 — 2026-09-02",
            "[#812](https://github.com/example/widgetlib/pull/812)", "- A `timeout` option on every client call.");
        text.Should().StartWith("# Changelog\n\nAll notable changes", "the content's own heading replaces the page title");
        text.Should().NotContain("[Docs]", "the sidebar is navigation");
    }

    [Fact]
    public void ReferenceDocs_KeepTheWholeSynopsisAndTheParameterTable()
    {
        var text = Extract("docs-reference.html");

        text.Should().Contain("CREATE [ OR REPLACE ] WIDGET name ON table_name\n    [ WITH ( option = value [, ... ] ) ]");
        text.Should().Contain("| Name | Type | Default | Description |");
        text.Should().Contain("| `batch_size` | integer | 100 | Rows handled per call. |");
        text.Should().Contain("`SHARE ROW EXCLUSIVE`");
    }

    [Fact]
    public void NewsFrontPage_KeepsTheHeadlines_AndDropsNavigationAndAds()
    {
        var text = Extract("news-front.html");

        text.Should().ContainAll(
            "Climate summit ends with a deal on methane",
            "Chipmaker opens its third plant in Arizona",
            "A comet will be visible to the naked eye this week",
            "(https://www.example.com/world/2026/11/02/summit-ends)");
        text.Should().NotContainAny("ads.example.net", "Contact us", "Math.random");
    }

    [Fact]
    public void ProductPage_KeepsPriceDescriptionAndSpecs_AndDropsTheCartForm()
    {
        var text = Extract("product-page.html");

        text.Should().ContainAll("Trailblazer 2 Backpack", "$129.00", "28-litre daypack", "| Weight | 1.1 kg |", "4.7 out of 5");
        text.Should().NotContainAny("Add to cart", "csrf", "98f7a6", "Forest", "Cart (0)", "@type");
    }

    [Fact]
    public void EncyclopediaArticle_KeepsTheProse_AndDropsSiteNavigation()
    {
        var text = Extract("wiki-article.html");

        text.Should().ContainAll("The **gleaming owl** (*Strix lucida*)", "Adults measure 35 to 40 centimetres", "## Range");
        text.Should().NotContainAny("Random article", "Search", "This page was last edited");
    }

    [Fact]
    public void Links_AreAbsoluteFromTheBase_AndUnsafeOrEmptyOnesLoseTheirTarget()
    {
        var text = Extract("links-and-base.html");

        text.Should().Contain("[installation guide](https://docs.example.com/v2/guide/install.html)");
        text.Should().Contain("[API reference](https://docs.example.com/reference/)");
        text.Should().Contain("[announcement](https://other.example.org/blog?id=4#top)");
        text.Should().Contain("(mailto:help@example.com)");
        text.Should().ContainAll("this script link", "this anchor", "this data link", "An image link that");
        text.Should().NotContainAny("javascript:", "#section-2", "data:text", "onclick", "data-track", "full.png", "thumb.png", "[]");
    }

    [Fact]
    public void StatusPage_WithoutAnArticle_FallsBackToTheBody()
    {
        var text = Extract("status-page.html");

        text.Should().ContainAll("Partially degraded service", "Webhooks", "Degraded performance", "No incidents reported");
    }

    [Fact]
    public void StatusPage_WithASelectorOfSeveralElements_KeepsThemInOrder()
    {
        var text = Extract("status-page.html", ".component");

        // Adjacent spans render without a space between them, and the text keeps it that way.
        text.Should().Be("APIOperational\n\nWebhooksDegraded performance\n\nDashboardOperational");
    }

    [Fact]
    public void NestedSelectorMatches_KeepOnlyTheOutermost_InDocumentOrder()
    {
        var html = "<html><body><div class='x'>A<div class='x'>B<div class='x'>C</div></div></div><p>gap</p><div class='x'>D</div>" +
                   string.Concat(Enumerable.Range(0, 3000).Select(i => $"<div class='x'>{i}</div>")) + "</body></html>";

        var text = SourceText.Clean(WebPageExtractor.Extract(html, PageUri, ".x"));

        text.Should().StartWith("A\n\nB\n\nC\n\nD\n\n0\n\n1");
        text.Split("\n\n").Should().HaveCount(3004, "each outermost match once (its nested divs are blocks of their own), with nothing repeated");
    }

    [Fact]
    public void AJavaScriptOnlyPage_HasNoText()
    {
        Extract("js-only.html").Should().NotContain("enable JavaScript").And.NotContain("index-4f2a");
        Extract("js-only.html").Replace("# Dashboard", "").Trim().Should().BeEmpty();
    }

    [Fact]
    public void ASelectorThatMatchesNothing_OrIsInvalid_Fails()
    {
        var act = () => Extract("pricing-cards.html", "#no-such-thing");
        act.Should().Throw<SourceReadException>().WithMessage("*matched nothing*");

        var invalid = () => Extract("pricing-cards.html", "div[[");
        invalid.Should().Throw<SourceReadException>().WithMessage("*not valid*");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("#plans > .plan:nth-child(2)", null)]
    [InlineData("div[[", "is not valid")]
    public void ValidateSelector(string? selector, string? error)
    {
        var result = WebPageExtractor.ValidateSelector(selector);

        if (error is null)
            result.Should().BeNull();
        else
            result.Should().Contain(error);
        WebPageExtractor.ValidateSelector(new string('a', WebPageExtractor.MaxSelectorLength + 1)).Should().Contain("characters");
    }

    [Fact]
    public void MarkupThatChangesOnEveryLoad_DoesNotChangeTheHash()
    {
        var baseline = SourceText.Hash(Extract("blog-article.html"));

        SourceText.Hash(Extract("noise-a.html")).Should().Be(baseline, "a server comment changed");
        SourceText.Hash(Extract("noise-b.html")).Should().Be(baseline,
            "nonces, tokens, styles, class names, cache-busting image and script URLs, tracking pixels, ads and the cookie banner changed");
    }

    [Fact]
    public void ARealEdit_ChangesTheHash()
    {
        var edited = Extract("noise-edited.html");

        SourceText.Hash(edited).Should().NotBe(SourceText.Hash(Extract("blog-article.html")));
        edited.Should().Contain("Nine months in, we have had one queue incident");
    }

    [Fact]
    public void AWindows1252Page_DecodesWithItsDeclaredCharset()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", "WebPages", "windows-1252.html"));

        var charset = WebPageConnector.MetaCharset(bytes);
        var text = SourceText.Clean(WebPageExtractor.Extract(CodePagesEncodingProvider.Instance.GetEncoding(charset!)!.GetString(bytes), PageUri, null));

        charset.Should().Be("windows-1252");
        text.Should().ContainAll("Café menu – autumn", "naïve", "crème brûlée", "“house”", "€4.50", "grandmother’s");
    }

    [Fact]
    public void LongPages_AreCut()
    {
        var html = new StringBuilder("<html><body><article><h1>Long</h1>");
        for (var i = 0; i < 6000; i++)
            html.Append($"<p>Paragraph {i} with enough words to count as real article text for the reader.</p>");
        html.Append("</article></body></html>");

        var text = WebPageExtractor.Extract(html.ToString(), PageUri, null);

        text.Length.Should().BeLessThanOrEqualTo(WebPageExtractor.MaxMarkdownChars + 30);
        text.Should().EndWith("[... page truncated ...]");
    }
}
