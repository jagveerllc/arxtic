using Arxtic.Application.Connectors;
using System.Net;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Connectors;

public class RssConnectorTests
{
    private const string Config = """{"feedUrl":"https://blog.example.com/feed.xml"}""";

    private static string Feed(params string[] items) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <rss version="2.0"><channel><title>Example blog</title><description>Posts</description>
        {string.Join("\n", items)}
        </channel></rss>
        """;

    private const string WithGuid = """
        <item><title>Second post</title><guid isPermaLink="false">post-2</guid><link>https://blog.example.com/2</link>
        <pubDate>Mon, 02 Nov 2026 09:00:00 GMT</pubDate><description>&lt;p&gt;Hello &lt;b&gt;again&lt;/b&gt;&lt;/p&gt;</description></item>
        """;
    private const string LinkOnly = """<item><title>First post</title><link>https://blog.example.com/1</link></item>""";
    private const string Neither = """<item><title>Untitled note</title><pubDate>Sun, 01 Nov 2026 09:00:00 GMT</pubDate></item>""";

    private static RssConnector Connector(FakeHttpMessageHandler handler) =>
        new(TestOutbound.On(() => handler), TestCredentials.App(), NullLogger<RssConnector>.Instance);

    [Theory]
    [InlineData("https://blog.example.com/feed.xml", "needs an address")]
    [InlineData("""{"feedUrl":"ftp://blog.example.com/feed.xml"}""", "http")]
    [InlineData("""{"feedUrl":"https://blog.example.com/feed.xml","maxItems":0}""", "between 1 and 100")]
    [InlineData("""{"feedUrl":"https://blog.example.com/feed.xml","maxItems":101}""", "between 1 and 100")]
    [InlineData("""{"feedUrl":"https://blog.example.com/feed.xml","maxItems":100}""", null)]
    public void Settings_NeedAnAddressAndAReasonableNumberOfItems(string config, string? says)
    {
        var wrong = Connector(new FakeHttpMessageHandler(_ => Http.Ok(Feed()))).ValidateConfig(config);

        if (says is null)
            wrong.Should().BeNull();
        else
            wrong.Should().Contain(says);
    }

    [Fact]
    public async Task Changed_ReportsItemsWithStableKeys()
    {
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(_ => Http.Ok(Feed(WithGuid, LinkOnly, Neither), "application/rss+xml"))),
            ConnectorType.Rss, Config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        result.NewItems.Select(i => i.Key).Take(2).Should().Equal("post-2", "https://blog.example.com/1");
        result.NewItems[0].Should().Be(new SourceItem("post-2", "Second post", "https://blog.example.com/2",
            new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero), "Hello again"));
        result.NewItems[2].Key.Should().StartWith("sha256:");
        check.Latest.Text.Should().Contain("## Second post\n*2026-11-02 09:00 UTC*\nHello again\nLink: https://blog.example.com/2");
    }

    [Fact]
    public async Task AKeyInTheAddress_IsSentAsItWasEntered()
    {
        Uri? asked = null;
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(request =>
            {
                asked = request.RequestUri;
                return Http.Ok(Feed(LinkOnly), "application/rss+xml");
            })), ConnectorType.Rss, """{"feedUrl":"https://blog.example.com/feed.xml?tag=ai&token=s3cr%2Bt"}""");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        check.Source.ConnectionConfig.Should().Contain("?tag=ai&token=").And.NotContain("s3cr");
        asked!.AbsoluteUri.Should().Be("https://blog.example.com/feed.xml?tag=ai&token=s3cr%2Bt");
    }

    [Fact]
    public async Task ANewItem_IsChanged_WithOnlyThatItemNew()
    {
        var feeds = new Queue<string>([Feed(LinkOnly), Feed(WithGuid, LinkOnly)]);
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(_ => Http.Ok(feeds.Dequeue(), "application/rss+xml"))),
            ConnectorType.Rss, Config);
        await check.CheckAsync();

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Changed);
        result.NewItems.Should().ContainSingle().Which.Key.Should().Be("post-2");
    }

    [Theory]
    [InlineData("https://support.example.com/hc/en-us", "/api/v2/help_center/en-us/articles.json")]
    [InlineData("https://support.example.com/hc/", "/api/v2/help_center/articles.json")]
    [InlineData("https://support.example.com/hc/en-us/sections/360001-Release-notes", "/api/v2/help_center/en-us/sections/360001/articles.json")]
    [InlineData("https://support.example.com/hc/pt-BR/categories/42", "/api/v2/help_center/pt-br/categories/42/articles.json")]
    public async Task APublicHelpCenter_ReadsAsAFeedOfItsArticles_NewestFirst(string address, string api)
    {
        const string answer = """
            {"articles": [
              {"id": 1500005292701, "title": "Seats & roles", "html_url": "https://support.example.com/hc/en-us/articles/1500005292701-Seats",
               "created_at": "2026-11-01T09:00:00Z", "edited_at": "2026-11-02T10:30:00Z", "updated_at": "2026-11-02T11:59:00Z",
               "body": "<h2>Seats</h2><p>A team has at most <b>50</b> seats.\u0000</p>"},
              {"id": 7, "title": "Hello", "html_url": "https://support.example.com/hc/en-us/articles/7", "created_at": "2026-10-01T09:00:00Z",
               "edited_at": "2026-10-01T09:00:00Z", "updated_at": "2026-11-02T11:58:00Z", "body": null}
            ], "count": 2}
            """;
        var handler = new FakeHttpMessageHandler(_ => Http.Ok(answer, "application/json"));
        var check = new ConnectorCheck(Connector(handler), ConnectorType.Rss, $$"""{"feedUrl":"{{address}}"}""");

        var result = await check.CheckAsync();

        handler.Requests.Single().RequestUri!.PathAndQuery.Should().Be($"{api}?sort_by=created_at&sort_order=desc&per_page=25");
        result.NewItems.Should().Equal(
            new SourceItem("1500005292701", "Seats & roles", "https://support.example.com/hc/en-us/articles/1500005292701-Seats",
                new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero), "Seats A team has at most 50 seats."),
            new SourceItem("7", "Hello", "https://support.example.com/hc/en-us/articles/7", new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero), null));
        check.Latest.Text.Should().Contain("## Seats & roles\n*2026-11-01 09:00 UTC, updated 2026-11-02 10:30*\n").And.NotContain("11:5", "votes aren't edits");
    }

    [Fact]
    public async Task AnAddressLikeAHelpCenters_WithoutOne_SaysSo()
    {
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(_ => Http.Ok("<html></html>"))), ConnectorType.Rss,
            """{"feedUrl":"https://www.example.com/hc"}""");

        (await check.CheckAsync()).Error.Should().Be("That address has no public Zendesk help center.");
    }

    [Fact]
    public async Task Unchanged_On304_AndWhenTheFeedIsTheSame()
    {
        var responses = new Queue<HttpResponseMessage>([
            Http.Ok(Feed(LinkOnly), "application/rss+xml", etag: "W/\"feed-1\""),
            Http.Status(HttpStatusCode.NotModified),
            Http.Ok(Feed(LinkOnly), "application/rss+xml")]);
        var handler = new FakeHttpMessageHandler(_ => responses.Dequeue());
        var check = new ConnectorCheck(Connector(handler), ConnectorType.Rss, Config);

        await check.CheckAsync();
        var notModified = await check.CheckAsync();
        var sameContent = await check.CheckAsync();

        handler.Requests[1].Header("If-None-Match").Should().Be("W/\"feed-1\"");
        notModified.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        sameContent.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        sameContent.NewItems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("<html><body>Not a feed</body></html>", HttpStatusCode.OK, "no RSS or Atom feed")]
    [InlineData("", HttpStatusCode.InternalServerError, "500")]
    public async Task Failed(string body, HttpStatusCode status, string error)
    {
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(_ =>
            status == HttpStatusCode.OK ? Http.Ok(body, "text/html") : Http.Status(status))), ConnectorType.Rss, Config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Contain(error);
    }

    [Fact]
    public void MaxItems_LimitsTheItems()
    {
        var feed = Feed(Enumerable.Range(1, 30).Select(i => $"<item><title>Post {i}</title><guid>p{i}</guid></item>").ToArray());

        var (_, items) = RssConnector.Normalize(feed, null, 5);

        items.Select(i => i.Key).Should().Equal("p1", "p2", "p3", "p4", "p5");
    }
}
