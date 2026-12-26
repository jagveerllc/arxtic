using System.Net;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors;

public class WebPageConnectorTests
{
    private const string Page = "https://www.example.com/pricing";

    private static WebPageConnector Connector(Func<HttpMessageHandler> handler, int maxBytes = 2 * 1024 * 1024) =>
        WebPages.Connector(TestOutbound.On(handler), new SourcesOptions { WebPage = new WebPageSourceOptions { UserAgent = "TestAgent/1.0", MaxBytes = maxBytes } });

    private static ConnectorCheck Check(FakeHttpMessageHandler handler, string config = $$"""{"url":"{{Page}}"}""") =>
        new(Connector(() => handler), ConnectorType.WebPage, config);

    private static string Html(string body) =>
        $"<html><head><title>Plans</title></head><body><article><h1>Plans</h1><p>{body} {new string('.', 10)}</p>" +
        "<p>Every plan includes unlimited projects, email support and a thirty day trial, so teams can try it first.</p>" +
        "<p>Prices are per user per month, billed yearly; monthly billing costs a little more for every plan.</p></article></body></html>";

    [Fact]
    public async Task Changed_ThenNotModified_ThenChanged()
    {
        var bodies = new Queue<HttpResponseMessage>(
        [
            Http.Ok(Html("Pro costs $20."), etag: "\"v1\"", lastModified: "Mon, 02 Nov 2026 12:00:00 GMT"),
            Http.Status(HttpStatusCode.NotModified),
            Http.Ok(Html("Pro costs $25."), etag: "\"v2\"")
        ]);
        var handler = new FakeHttpMessageHandler(_ => bodies.Dequeue());
        var check = Check(handler);

        var first = await check.CheckAsync();
        var second = await check.CheckAsync();
        var third = await check.CheckAsync();

        first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Snapshots.Snapshots.First().Text.Should().Contain("Pro costs $20.");
        second.Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        second.SnapshotId.Should().Be(first.SnapshotId);
        handler.Requests[1].Header("If-None-Match").Should().Be("\"v1\"");
        handler.Requests[1].Header("If-Modified-Since").Should().Be("Mon, 02 Nov 2026 12:00:00 GMT");
        third.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.DiffFromPrevious.Should().Contain("-Pro costs $20.").And.Contain("+Pro costs $25.");
        check.Latest.ETag.Should().Be("\"v2\"");
        handler.Requests.Should().OnlyContain(r => r.Header("User-Agent") == "TestAgent/1.0");
    }

    private const string FileId = "1BxiMVs0XRA5nFMdKvBdBZjgmUUqptlbs74OgvE2upms";

    [Theory]
    [InlineData($"spreadsheets/d/{FileId}/edit?gid=0#gid=7&range=A1:C4", $"spreadsheets/d/{FileId}/export?format=csv&gid=7&range=A1%3AC4")]
    [InlineData($"spreadsheets/u/1/d/{FileId}/edit?usp=sharing", $"spreadsheets/d/{FileId}/export?format=csv")]
    [InlineData($"document/d/{FileId}/edit?tab=t.0", $"document/d/{FileId}/export?format=md&tab=t.0")]
    [InlineData("spreadsheets/d/e/2PACX-1vQpublished/pubhtml?gid=0", "spreadsheets/d/e/2PACX-1vQpublished/pubhtml?gid=0")]
    public async Task ALinkToAPublicGoogleFile_ReadsTheFile_NotTheAppAroundIt(string link, string read)
    {
        var handler = new FakeHttpMessageHandler(_ => Http.Ok("Plan,Price\r\nPro,$20\r\n", "text/csv"));
        var check = Check(handler, $$"""{"url":"https://docs.google.com/{{link}}"}""");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        handler.Requests.Single().RequestUri!.AbsoluteUri.Should().Be($"https://docs.google.com/{read}");
        check.Latest.Text.Should().Be("| Plan | Price |\n| --- | --- |\n| Pro | $20 |");
    }

    [Fact]
    public async Task AGoogleFileThatNeedsASignIn_SaysHowToShareIt()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "docs.google.com"
            ? Http.Redirect("https://accounts.google.com/ServiceLogin?continue=x")
            : Http.Ok("<html><body>Sign in</body></html>"));
        var check = Check(handler, $$"""{"url":"https://docs.google.com/document/d/{{FileId}}/edit"}""");

        (await check.CheckAsync()).Error.Should().StartWith("Google doesn't show that file without a sign-in. Share it");
    }

    [Fact]
    public async Task Unchanged_WhenOnlyMarkupChanges_EvenWithoutValidators()
    {
        var bodies = new Queue<string>([
            WebPageExtractorTests.Fixture("blog-article.html"),
            WebPageExtractorTests.Fixture("noise-b.html"),
            WebPageExtractorTests.Fixture("noise-edited.html")]);
        var check = Check(new FakeHttpMessageHandler(_ => Http.Ok(bodies.Dequeue())));

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.DiffFromPrevious.Should().Contain("+Nine months in, we have had one queue incident");
    }

    [Fact]
    public async Task Selector_WatchesOnlyThatPart()
    {
        var html = WebPageExtractorTests.Fixture("pricing-cards.html");
        var bodies = new Queue<string>([html, html.Replace("Frequently asked questions", "FAQ"), html.Replace("$20", "$24")]);
        var check = Check(new FakeHttpMessageHandler(_ => Http.Ok(bodies.Dequeue())), $$"""{"url":"{{Page}}","selector":"#plans"}""");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged, "the FAQ is outside the selector");
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.Text.Should().Contain("$24 / user / month").And.NotContain("FAQ");
    }

    [Theory]
    [InlineData("404", "There is nothing at the source's address any more (404).")]
    [InlineData("pdf", "The page is application/pdf, not HTML or text.")]
    [InlineData("empty", "The page has no readable text.")]
    [InlineData("sign-in", "The page asks people to sign in")]
    [InlineData("sign-in address", "The page asks people to sign in")]
    [InlineData("selector", "matched nothing")]
    public async Task Failed(string kind, string error)
    {
        var handler = new FakeHttpMessageHandler(request => kind switch
        {
            "404" => Http.Status(HttpStatusCode.NotFound),
            "pdf" => Http.Ok("%PDF-1.7", "application/pdf"),
            "empty" => Http.Ok(WebPageExtractorTests.Fixture("js-only.html")),
            "sign-in" => Http.Ok(Html("Welcome back. <form><input name=user><input type=Password name=pass><button>Go</button></form>")),
            "sign-in address" => request.RequestUri!.AbsolutePath == "/pricing"
                ? Http.Redirect("https://www.example.com/users/sign_in?next=pricing", HttpStatusCode.Found)
                : Http.Ok(Html("Continue with your email address.")),
            _ => Http.Ok(Html("Pro costs $20."))
        });
        var config = kind == "selector" ? $$"""{"url":"{{Page}}","selector":"#plans"}""" : $$"""{"url":"{{Page}}"}""";
        var check = Check(handler, config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Contain(error);
        check.Snapshots.Snapshots.Should().ContainSingle().Which.Status.Should().Be(SourceSnapshotStatus.Failed);
        check.Source.HealthStatus.Should().Be(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task APageWithASignInBoxInItsHeader_IsRead()
    {
        var page = Html("<header><input type=password></header><article><p>" + string.Join("</p><p>", Enumerable.Repeat("Pro costs $20 per user and month, billed yearly.", 40)) + "</p></article>");
        var connector = Connector(() => new FakeHttpMessageHandler(_ => Http.Ok(page)));

        (await connector.FetchAsync(Source(), null, CancellationToken.None)).Text.Should().Contain("Pro costs $20");
    }

    [Fact]
    public async Task MarkdownAndPlainTextResponses_AreKeptAsTheyAre()
    {
        var connector = Connector(() => new FakeHttpMessageHandler(_ => Http.Ok("# Notes\n\n- one", "text/markdown")));

        var fetch = await connector.FetchAsync(Source(), null, CancellationToken.None);

        fetch.Text.Should().Be("# Notes\n\n- one");
        fetch.ContentType.Should().Be("text/markdown");
    }

    [Fact]
    public async Task ARedirect_IsFollowed_WithTheValidatorsOnEveryHop_AndLinksResolvedAgainstTheFinalUrl()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "www.example.com"
            ? Http.Redirect("https://cdn.example.org/v2/pricing", HttpStatusCode.MovedPermanently)
            : Http.Ok(Html("See the <a href=\"terms\">terms</a>.")));
        var connector = Connector(() => handler);

        var fetch = await connector.FetchAsync(Source(), new("\"v1\"", null), CancellationToken.None);

        handler.Requests.Select(r => r.RequestUri!.ToString()).Should().Equal(Page, "https://cdn.example.org/v2/pricing");
        handler.Requests.Should().OnlyContain(r => r.Header("If-None-Match") == "\"v1\"" && r.Header("User-Agent") == "TestAgent/1.0");
        fetch.Text.Should().Contain("[terms](https://cdn.example.org/v2/terms)");
    }

    [Theory]
    [InlineData("http://169.254.169.254/computeMetadata/v1/")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://localhost/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    [InlineData("http://metadata.google.internal/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://www.example.com/")]
    public async Task ARedirectToAPrivateAddressOrAnotherScheme_IsRefused_BeforeAnyRequestGoesThere(string location)
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "www.example.com"
            ? Http.Redirect(location)
            : Http.Ok("secret"));
        var connector = Connector(() => handler);

        var act = () => connector.FetchAsync(Source(), null, CancellationToken.None);

        await act.Should().ThrowAsync<OutboundException>();
        handler.Requests.Should().ContainSingle().Which.RequestUri!.Host.Should().Be("www.example.com");
    }

    [Fact]
    public async Task APageOverTheSizeLimit_Fails()
    {
        var connector = Connector(() => new FakeHttpMessageHandler(_ => Http.Ok(Html(new string('x', 70_000)))), maxBytes: 64 * 1024);

        var act = () => connector.FetchAsync(Source(), null, CancellationToken.None);

        (await act.Should().ThrowAsync<OutboundException>()).WithMessage("*longer than 64 KB*");
    }

    [Theory]
    [InlineData("""{"url":"https://example.com/pricing"}""", null)]
    [InlineData("""{"url":"https://example.com/pricing","selector":"#plans .price"}""", null)]
    [InlineData(null, "needs a URL")]
    [InlineData("""{"selector":"#plans"}""", "needs a URL")]
    [InlineData("""{"url":"ftp://example.com/"}""", "starts with https://")]
    [InlineData("""{"url":"http://192.168.1.10/"}""", "isn't on the public internet")]
    [InlineData("""{"url":"http://localhost:5080/api"}""", "isn't on the public internet")]
    [InlineData("""{"url":"not json""", "needs a URL")]
    public void ValidateConfig(string? config, string? error)
    {
        var result = Connector(() => throw new InvalidOperationException()).ValidateConfig(config);

        if (error is null)
            result.Should().BeNull();
        else
            result.Should().Contain(error);
    }

    [Theory]
    [InlineData("div[[", "is not valid")]
    [InlineData("section div div div div div div div div div div", "at most 3 descendant (space) or ~ combinators")]
    [InlineData("p:has(a)", "can't use :has()")]
    [InlineData(":/**/is(:/**/nth-child(n of :/**/nth-child(n of p)))", "can't contain comments")]
    public void ValidateConfig_ASelectorProblem_IsInvalidConfig(string selector, string error)
    {
        var act = () => Connector(() => throw new InvalidOperationException())
            .ValidateConfig($$"""{"url":"https://example.com/","selector":"{{selector}}"}""");

        var problem = act.Should().Throw<InvalidConfigException>().Which;
        problem.Code.Should().Be("invalid-config");
        problem.Status.Should().Be(400);
        problem.Message.Should().Contain(error);
    }

    [Theory]
    [InlineData("section div div div div div", "The CSS selector can have at most 3 descendant (space) or ~ combinators")]
    [InlineData(":/**/is(:/**/nth-child(n of :/**/nth-child(n of p)))", "The CSS selector can't contain comments")]
    public async Task AStoredSelectorPastTheCap_FailsTheCheck_WithoutFetchingThePage(string selector, string error)
    {
        var handler = new FakeHttpMessageHandler(_ => Http.Ok(Html("Pro costs $20.")));
        var check = Check(handler, $$"""{"url":"{{Page}}","selector":"{{selector}}"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Contain(error);
        handler.Requests.Should().BeEmpty();
    }

    private static Source Source(string config = $$"""{"url":"{{Page}}"}""") =>
        new(Guid.NewGuid(), ConnectorType.WebPage, "Pricing", config);
}
