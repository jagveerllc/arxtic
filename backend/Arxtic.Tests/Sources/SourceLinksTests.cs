using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>What a citation's link tells: to people of the workspace and the model, and to anybody (C16.3, C21).</summary>
public sealed class SourceLinksTests
{
    [Theory]
    [InlineData("https://example.com/news?id=4711&page=2", "https://example.com/news?id=4711&page=2")]
    [InlineData("https://example.com/news?category=signals&monkey=1", "https://example.com/news?category=signals&monkey=1")]
    [InlineData("https://bot:pa55@example.com/news?id=1#top", "https://example.com/news?id=1")]
    [InlineData("https://api.example.com/v1?key=abc", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?q=x&API_KEY=abc", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?appid=abc", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?access%5Ftoken=abc", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?X-Goog-Expires=60", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?u=9f8e7d6c5b4a39281706f5e4d3c2b1a0", "https://api.example.com/v1")]
    [InlineData("https://api.example.com/v1?9f8e7d6c5b4a39281706f5e4d3c2b1a0", "https://api.example.com/v1")]
    [InlineData("ftp://example.com/news", null)]
    [InlineData("not a url", null)]
    public void InTheWorkspace_ALinkHasNoPasswordAndNoKey(string url, string? shown)
    {
        SourceLinks.UrlOf(Source(ConnectorType.Api, $$"""{"url":"{{url}}"}""")).Should().Be(shown);
        SourceLinks.UrlOf(Source(ConnectorType.Rss, $$"""{"feedUrl":"{{url}}"}""")).Should().Be(shown);
    }

    [Theory]
    [InlineData(ConnectorType.WebPage, "https://bot:pa55@example.com/news?id=1#top", "https://example.com/news")]
    [InlineData(ConnectorType.Rss, "https://blog.example.com/2?utm=x", "https://blog.example.com/2")]
    [InlineData(ConnectorType.Api, "https://api.example.com/v1", null)]
    [InlineData(ConnectorType.Notion, "https://www.notion.so/acme/Plan", null)]
    [InlineData(ConnectorType.WebPage, "javascript:alert(1)", null)]
    [InlineData(ConnectorType.WebPage, null, null)]
    public void ForAnybody_ALinkIsAPublicPageWithoutItsQuery(ConnectorType type, string? url, string? shown) =>
        SourceLinks.PublicUrl(Source(type, "{}"), url).Should().Be(shown);

    [Fact]
    public void ForAnybody_ARepositoryHasALink_OnlyWhileItIsReadWithoutAnAccount()
    {
        var source = Source(ConnectorType.GitHub, Widgets);
        const string release = "https://github.com/Acme/widgets/releases/tag/v2";
        SourceLinks.PublicUrlOf(source).Should().BeNull("it was never read");

        Read(source, openly: false);
        SourceLinks.PublicUrlOf(source).Should().BeNull("a token or the project's connection read it");
        SourceLinks.PublicUrl(source, release).Should().BeNull();

        Read(source, openly: true);
        SourceLinks.PublicUrlOf(source).Should().Be("https://github.com/acme/widgets");
        SourceLinks.PublicUrl(source, release).Should().Be(release);

        for (var i = 0; i < 3; i++)
            source.RecordCheck(DateTime.UtcNow, "There is nothing at the source's address any more (404).", changed: false, TimeSpan.FromDays(1));
        source.IsUnreadable.Should().BeTrue();
        SourceLinks.PublicUrlOf(source).Should().BeNull("it may be private now");
    }

    [Fact]
    public void ForAnybody_ACitationOfAnotherRepository_HasNoLink()
    {
        var source = Source(ConnectorType.GitHub, """{"owner":"acme","repo":"handbook"}""");
        Read(source, openly: false);

        source.UpdateConnectionConfig(Widgets);
        SourceLinks.PublicUrlOf(source).Should().BeNull("the new settings were never read");

        Read(source, openly: true);
        SourceLinks.PublicUrlOf(source).Should().Be("https://github.com/acme/widgets");
        SourceLinks.PublicUrl(source, "https://github.com/acme/handbook/releases/tag/v1").Should().BeNull();
        SourceLinks.PublicUrl(source, "https://github.com/acme/widgets-private").Should().BeNull();
    }

    private const string Widgets = """{"owner":"acme","repo":"widgets"}""";

    private static Source Source(ConnectorType type, string settings) => new(Guid.NewGuid(), type, "Source", settings);

    private static void Read(Source source, bool openly) =>
        source.RecordCheck(DateTime.UtcNow, error: null, changed: true, TimeSpan.FromDays(1), openly);
}
