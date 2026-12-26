using AngleSharp.Html.Parser;
using Arxtic.Application.Connectors;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// Web page selectors can't hold the extraction slot: only <see cref="WebPageSelectorGrammar"/> is accepted, in which
/// no selector argument can sit inside another, with a cap on the combinators AngleSharp backtracks on; and
/// <see cref="WebPageSelector.SelectAll"/> finds what <c>QuerySelectorAll</c> finds without backtracking, within its
/// own budget. The timing cases are in <see cref="WebPageLimitsTests"/>, the differential fuzz in
/// <see cref="WebPageSelectorFuzzTests"/>.
/// </summary>
public class WebPageSelectorTests
{
    [Theory]
    [InlineData("section div div div div div div div div div div", "at most 3 descendant")]
    [InlineData("a b c d e", "at most 3 descendant")]
    [InlineData("a ~ b ~ c ~ d ~ e", "at most 3 descendant")]
    [InlineData("a b ~ c > d e ~ f", "at most 3 descendant")]
    [InlineData("p, a b c d e", "at most 3 descendant")]
    [InlineData("p:has(a)", "can't use :has()")]
    [InlineData("div :has(> a)", "can't use :has()")]
    [InlineData("p:is(.a)", "can't use :is()")]
    [InlineData(":where(a)", "can't use :where()")]
    [InlineData(":matches(a)", "can't use :matches()")]
    [InlineData("p:contains(x)", "can't use :contains()")]
    [InlineData("p:lang(en)", "can't use :lang()")]
    [InlineData("p:dir(ltr)", "can't use :dir()")]
    [InlineData("a:hover", "can't use :hover")]
    [InlineData("p::before", "pseudo-elements")]
    [InlineData("p:not(:has(a))", ":not() takes only type, class, id and attribute")]
    [InlineData("p:not(:first-child)", ":not() takes only type, class, id and attribute")]
    [InlineData("p:not(footer p)", ":not() takes one compound")]
    [InlineData("p:not(.a, .b)", ":not() takes one compound")]
    [InlineData("li:nth-child(2n of .x)", "without \"of\"")]
    [InlineData("li:nth-child(2n+1 OF li)", "without \"of\"")]
    [InlineData("li:nth-child(foo)", "without \"of\"")]
    // The parser AngleSharp uses for nth arguments also reads "of" after these.
    [InlineData(":is(:nth-child(n (of p)))", "can't use :is()")]
    [InlineData(":not(:nth-child(n <!--of p))", ":not() takes only type, class, id and attribute")]
    [InlineData("p:nth-child(n (of p))", "without \"of\"")]
    [InlineData("p:nth-child(n <!--of p)", "without \"of\"")]
    [InlineData("p:nth-child(n :of p)", "without \"of\"")]
    [InlineData("p:nth-child(n ::of p)", "without \"of\"")]
    [InlineData("p:nth-child(n :of(p))", "without \"of\"")]
    [InlineData("p:\\69s(:nth-child(n of p))", "backslash escapes")]
    [InlineData("p:not(/* a comment */ .a)", "comments")]
    [InlineData(":/**/is(:/**/nth-child(n of :/**/nth-child(n of p)))", "comments")]
    [InlineData(".md\\:flex", "backslash escapes")]
    [InlineData("[title=\"a\"]/**/p", "comments")]
    [InlineData("col || td", "is not valid")]
    [InlineData("a >>> b", "is not valid")]
    [InlineData("p:nth-child(2n of p:nth-child(2n of p))", "without \"of\"")]
    [InlineData("div[[", "is not valid")]
    [InlineData("#123", "is not valid")]
    [InlineData("p.caf\u00e9", "is not valid")]
    [InlineData("p\u00a0div", "is not valid")]
    [InlineData("--x", "is not valid")]
    [InlineData("a -->b", "is not valid")]
    [InlineData("u+a b", "is not valid")]
    [InlineData("[title=\"a\nb\"]", "is not valid")]
    [InlineData("&.a", "is not valid")]
    [InlineData("svg|rect", "is not valid")]
    [InlineData("ns|-b", "is not valid")]
    [InlineData("a[href$=\".pdf\" s]", "is not valid")]
    [InlineData("li:nth-child(-n + 3)", "without \"of\"")]
    public void Validate_RefusesSelectorsOutsideTheGrammar(string selector, string error)
    {
        WebPageSelector.Validate(selector).Should().Contain(error);
        WebPageExtractor.ValidateSelector(selector).Should().Contain(error);
    }

    /// <summary>Each way of writing "of" that AngleSharp's nth parser reads, six levels deep, in each pseudo-class.</summary>
    public static TheoryData<string> ExploitForms()
    {
        var data = new TheoryData<string>();
        foreach (var of in new[] { "of", " (of", " :of", " ::of", " :of(", " <!--of", "OF" })
        {
            foreach (var outer in new[] { ".last:is(", ".last:not(", ".last:where(", ".last:nth-child(n " })
            {
                var inner = "p";
                for (var level = 0; level < 6; level++)
                    inner = $":nth-child(n{(of.StartsWith(' ') ? "" : " ")}{of} {inner})";
                data.Add(outer + inner + ")");
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ExploitForms))]
    public void TheSixLevelForms_AreRefused(string selector) =>
        WebPageSelector.Validate(selector).Should().NotBeNull();

    [Theory]
    [InlineData("section div div div")]
    [InlineData("a ~ b ~ c ~ d")]
    [InlineData("a > b > c > d > e > f > g")]
    [InlineData("h2 + p ~ ul li")]
    [InlineData("a b c d, e f g h")]
    [InlineData("#plans > .plan:nth-child(2)")]
    [InlineData("article.post > h2.title")]
    [InlineData("div#main p:nth-of-type(2n+1)")]
    [InlineData("table tr:not(.ad) td")]
    [InlineData("[data-role=\"item\" i]")]
    [InlineData("ul li:first-child")]
    [InlineData("li:NTH-CHILD(odd), li:nth-last-child(-n+3), li:nth-last-child(-n +3), li:nth-last-of-type(EVEN)")]
    [InlineData(":root > body p:empty")]
    [InlineData("p:not(.a.b[data-x=\"1\"]):last-child")]
    [InlineData("a[href^='https://'][href$=\".pdf\" i], [lang|=en], [class~=x], [title*=y], [data-x=y i]")]
    [InlineData("[title=\"/* x */\"]")]
    [InlineData("[title='it\\'s /* not a comment */']")]
    [InlineData("[data-path=\"a\\\\b\"] > p")]
    [InlineData("*, *.a, p")]
    [InlineData("_private -leading_dash")]
    public void Validate_AllowsSelectorsInTheGrammar(string selector) =>
        WebPageSelector.Validate(selector).Should().BeNull();

    private static readonly string[] Selectors =
    [
        "p", "div p", "article p a", "body div > p", "h2 + p", "h2 ~ p", "ul > li", "ul li:nth-child(2n+1)", "h1 ~ * p",
        "main p:not(.lead)", ":scope p", "*|p", "a[href^=http]", ":is(h1, h2) + p", "table tr td", "section ~ section",
        "p:first-child", "nav a, footer a", "div div div", "li ~ li ~ li", "* > * > * > *", "body > * ~ * a",
        "[class*=plan] > h3", "li:nth-child(2n of .item)", "header ~ main section p", "li:nth-last-child(n of .item)",
        "p:is(:first-child, :nth-child(2))", ":not(.lead) + p", "li:nth-child(odd of li.item):not(:last-child)"
    ];

    private static readonly string[] Pages =
    [
        "pricing-cards.html", "blog-article.html", "docs-reference.html", "news-front.html", "status-page.html",
        "wiki-article.html", "changelog.html", "product-page.html"
    ];

    [Fact]
    public void SelectAll_FindsWhatQuerySelectorAllFinds()
    {
        var pages = Pages.Select(WebPageExtractorTests.Fixture)
            .Append(Mixed).Append(Nested(40, "<p>Deep text.</p>"));
        foreach (var html in pages)
        {
            using var document = new HtmlParser().ParseDocument(html);
            foreach (var selector in Selectors)
            {
                var found = WebPageSelector.SelectAll(document, selector, () => { });

                found.Should().Equal(document.QuerySelectorAll(selector), (a, b) => ReferenceEquals(a, b), selector);
            }
        }
    }

    [Fact]
    public void SelectAll_StopsPastItsBudget()
    {
        using var document = new HtmlParser().ParseDocument(Nested(300, "<p>Deep text.</p>"));

        var act = () => WebPageSelector.SelectAll(document, "section div div div", () => { }, maxVisits: 1000);

        act.Should().Throw<SourceReadException>().WithMessage("The CSS selector \"section div div div\" takes too much work on this page*");
        WebPageSelector.SelectAll(document, "section div div div", () => { }).Should().BeEmpty("the default budget is ample");
    }

    [Fact]
    public void SelectAll_RunsTheCheckpoint_WhichCanStopIt()
    {
        using var document = new HtmlParser().ParseDocument(
            "<html><body>" + string.Concat(Enumerable.Repeat("<p>Wide text.</p>", 5000)) + "</body></html>");
        var checkpoints = 0;

        var act = () => WebPageSelector.SelectAll(document, "section ~ p ~ p ~ p", () =>
        {
            if (++checkpoints == 3)
                throw new OperationCanceledException();
        });

        act.Should().Throw<OperationCanceledException>();
        checkpoints.Should().Be(3);
    }

    /// <summary>Lists, siblings at several levels, and nesting, for the combinators to disagree on.</summary>
    private const string Mixed = """
        <html><body>
          <header><nav><a href="/">Home</a><a href="http://x.example/">X</a></nav></header>
          <main>
            <h1>Title</h1>
            <section><h2>One</h2><p class="lead">a</p><p>b</p><div><p>c</p><h2>Two</h2><p>d</p></div></section>
            <section><ul><li class="item">1</li><li>2</li><li class="item">3</li><li class="item">4</li>
              <li><ul><li>5</li><li class="item">6</li></ul></li></ul></section>
            <table><tr><td>t</td></tr></table>
          </main>
          <footer><a href="/terms">Terms</a></footer>
        </body></html>
        """;

    private static string Nested(int depth, string inner) =>
        "<html><body>" + string.Concat(Enumerable.Repeat("<div>", depth)) + inner +
        string.Concat(Enumerable.Repeat("</div>", depth)) + "</body></html>";
}
