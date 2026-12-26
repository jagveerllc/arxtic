using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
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
    public async Task ForAnybody_ALinkIsAPublicPageWithoutItsQuery(ConnectorType type, string? url, string? shown) =>
        (await new PublicSourceLinks(new FakeOutsideAccounts()).UrlAsync(Source(type, "{}"), url, default)).Should().Be(shown);

    [Fact]
    public async Task ForAnybody_ARepositoryHasALink_OnlyWhenItWasReadWithoutAnAccount()
    {
        var accounts = new FakeOutsideAccounts();
        var open = Repository("""{"owner":"acme","repo":"widgets"}""");
        accounts.Add(open.ProjectId, ConnectorType.GitHub, details: """{"repositories":["acme/handbook"]}""");
        var links = new PublicSourceLinks(accounts);

        (await links.UrlOfAsync(open, default)).Should().Be("https://github.com/acme/widgets");
        (await links.UrlOfAsync(Repository("""{"owner":"Acme","repo":"Handbook"}""", open.ProjectId), default)).Should().BeNull("the project's connection reads it");
        (await links.UrlOfAsync(Repository("""{"owner":"acme","repo":"widgets","token":"ghp_secret"}"""), default)).Should().BeNull("it has a token of its own");
        (await links.UrlOfAsync(Source(ConnectorType.GitHub, """{"owner":"acme","repo":"widgets"}"""), default)).Should().BeNull("it was never read");
    }

    private static Source Source(ConnectorType type, string settings, Guid? projectId = null) => new(projectId ?? Guid.NewGuid(), type, "Source", settings);

    private static Source Repository(string settings, Guid? projectId = null)
    {
        var source = Source(ConnectorType.GitHub, settings, projectId);
        source.RecordCheck(DateTime.UtcNow, error: null, changed: true, TimeSpan.FromDays(1));
        return source;
    }
}
