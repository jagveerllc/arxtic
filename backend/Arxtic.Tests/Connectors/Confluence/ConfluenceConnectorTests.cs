using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Atlassian;
using Arxtic.Infrastructure.Connectors.Confluence;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Confluence;

/// <summary>
/// The Confluence connector (CONTRACTS C39.3) against the stub's fixtures: a page alone and with the pages below it, on
/// Cloud and on Data Center, the page's number in each kind of address, and what people read when it can't be read.
/// </summary>
public class ConfluenceConnectorTests
{
    private const string Address = "https://your-team.atlassian.net/wiki/spaces/ENG/pages/98316/Release+runbook";
    private const string Cloud = """{"site":"https://your-team.atlassian.net","flavor":"cloud","email":"mia@example.org"}""";

    private readonly FakeCredentialAccess _credentials = new();

    private (ConfluenceConnector Connector, ConnectorCheck Check, FakeHttpMessageHandler Handler) Setup(
        string config, Func<HttpRequestMessage, HttpResponseMessage>? respond = null, string metadata = Cloud)
    {
        var handler = IssueFixtures.Handler(respond ?? Site);
        var settings = Options.Create(new SourcesOptions());
        var connector = new ConfluenceConnector(
            new AtlassianApi(TestOutbound.On(handler), TestOutbound.Allow(), _credentials), settings, new WebPageExtractionGate(settings));
        var check = new ConnectorCheck(connector, ConnectorType.Confluence, config);
        _credentials.With(check.Source.ProjectId, ConnectorType.Confluence, "token-1", metadata: metadata);
        return (connector, check, handler);
    }

    /// <summary>The fixture's site: its first page, and the others below it.</summary>
    private static HttpResponseMessage Site(HttpRequestMessage request) =>
        Pages(all => Cql(request).StartsWith("id=", StringComparison.Ordinal) ? all.Take(1) : all.Skip(1));

    private static HttpResponseMessage Pages(Func<IEnumerable<JsonNode>, IEnumerable<JsonNode>> pick, bool more = false)
    {
        var answer = JsonNode.Parse(IssueFixtures.Read("confluence", "search.json"))!;
        var all = answer["results"]!.AsArray().Select(page => page!.DeepClone()).ToList();
        answer["results"] = new JsonArray([.. pick(all)]);
        if (more)
            answer["_links"]!["next"] = "/rest/api/content/search?start=50";
        return IssueFixtures.Answer(answer.ToJsonString());
    }

    private static string Cql(HttpRequestMessage request) => HttpUtility.ParseQueryString(request.RequestUri!.Query)["cql"]!;

    [Fact]
    public async Task APageAlone_IsItsTitleAndText()
    {
        var (connector, check, handler) = Setup($$"""{"page":"{{Address}}"}""");

        var fetch = await connector.FetchAsync(check.Source, null, default);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri!.GetLeftPart(UriPartial.Path).Should().Be("https://your-team.atlassian.net/wiki/rest/api/content/search");
        Cql(request).Should().Be("id=98316");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)).Should().Be("mia@example.org:token-1");
        fetch.ContentType.Should().Be("text/markdown");
        fetch.Text.ReplaceLineEndings("\n").Should().Be("# Release runbook\n\nReleases go out on **Tuesday** at 10:00.\n\n## Who to tell\n\n- Support\n- Sales");
        fetch.Items.Should().BeNull();
    }

    [Fact]
    public async Task ThePagesBelow_FollowByTitle_AndAreItemsWithTheNewestFirst()
    {
        var (connector, check, handler) = Setup("""{"page":"98316","below":true}""", metadata: """{"site":"https://wiki.example.org/confluence","flavor":"datacenter"}""");

        var fetch = await connector.FetchAsync(check.Source, null, default);

        handler.Requests.Select(Cql).Should().Equal("id=98316", "ancestor=98316 and type=page order by created desc");
        handler.Requests.Should().OnlyContain(r => r.RequestUri!.AbsolutePath == "/confluence/rest/api/content/search" && r.Headers.Authorization!.ToString() == "Bearer token-1");
        fetch.Text.Split('\n').Where(line => line.StartsWith("# ", StringComparison.Ordinal))
            .Should().Equal("# Release runbook", "# Announce a release", "# Roll back a release");
        fetch.Text.Should().Contain("| Changelog | The same day |").And.NotContain("left out");
        fetch.Items!.Select(i => i.Key).Should().Equal("confluence:98324", "confluence:98320");
        var newest = fetch.Items![0];
        newest.Title.Should().Be("Roll back a release");
        newest.Url.Should().Be("https://wiki.example.org/confluence/pages/viewpage.action?pageId=98324");
        newest.PublishedAt.Should().Be(new DateTimeOffset(2025, 11, 20, 15, 30, 0, TimeSpan.Zero));
        newest.Text.Should().StartWith("Run `release undo`");
    }

    [Fact]
    public async Task MorePagesThanAreRead_SaysSo()
    {
        var (connector, check, _) = Setup("""{"page":"98316","below":true}""", _ => Pages(all => all.Take(1), more: true));

        (await connector.FetchAsync(check.Source, null, default)).Text
            .Should().EndWith("[Arxtic read the newest 50 pages below this one; the rest are left out.]");
    }

    [Fact]
    public async Task APageThatIsntThere_OrIsOnAnotherSite_SaysSo()
    {
        var (_, missing, _) = Setup("""{"page":"98316"}""", _ => Pages(all => all.Take(0)));
        (await missing.CheckAsync()).Error.Should().Be("Confluence has no page with that number, or this account can't open it.");

        var (_, elsewhere, handler) = Setup("""{"page":"https://other.atlassian.net/wiki/spaces/ENG/pages/1/Home"}""");
        (await elsewhere.CheckAsync()).Error.Should()
            .Be("That page is on other.atlassian.net, but this project's Confluence account is for your-team.atlassian.net.");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusal_FailsTheCheck_WithoutConfluencesOwnText()
    {
        var (_, check, _) = Setup("""{"page":"98316"}""", _ => IssueFixtures.Answer("""{"message":"secret"}""", HttpStatusCode.Forbidden));

        (await check.CheckAsync()).Error.Should().Be("Confluence answered 403: this account can't search the site.");
    }

    [Theory]
    [InlineData("98316")]
    [InlineData(Address)]
    [InlineData("https://your-team.atlassian.net/wiki/spaces/ENG/pages/98316")]
    [InlineData("https://your-team.atlassian.net/wiki/spaces/ENG/pages/edit-v2/98316?draftShareId=1")]
    [InlineData("https://your-team.atlassian.net/wiki/spaces/ENG/overview?homepageId=98316")]
    [InlineData("https://wiki.example.org/pages/viewpage.action?spaceKey=ENG&pageId=98316#Release")]
    public void ThePagesNumber_IsInTheAddress(string page)
    {
        var (settings, error) = ConfluenceSettings.Parse(new JsonObject { ["page"] = page }.ToJsonString());

        error.Should().BeNull();
        settings!.PageId.Should().Be("98316");
    }

    [Theory]
    [InlineData(null, "A Confluence source needs a page:*")]
    [InlineData("""{"page":" "}""", "A Confluence source needs a page:*")]
    [InlineData("""{"page":"98316","space":"ENG"}""", "A Confluence source needs a page:*")]
    [InlineData("""{"page":"98316","below":"yes"}""", "A Confluence source needs a page:*")]
    [InlineData("""{"page":"Release runbook"}""", "That address doesn't hold the page's number.*")]
    [InlineData("""{"page":"https://wiki.example.org/display/ENG/Release+runbook"}""", "That address doesn't hold the page's number.*")]
    [InlineData("""{"page":"https://your-team.atlassian.net/wiki/x/DIAB"}""", "That address doesn't hold the page's number.*")]
    public void SettingsWithoutAPagesNumber_AreRefused(string? config, string error) =>
        ConfluenceSettings.Parse(config).Error.Should().Match(error);
}
