using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>Where each connector would send a source's credentials, read the way the connector reads its settings.</summary>
public class ConnectorDestinationTests
{
    private static readonly OutboundHttp NoNetwork = TestOutbound.None;

    [Theory]
    [InlineData("""{"url":"https://API.Example.com/v1/rates"}""", "https://api.example.com:443")]
    [InlineData("""{"URL":"http://api.example.com:8080/v1"}""", "http://api.example.com:8080")]
    [InlineData("https://api.example.com/plain", null)]
    [InlineData("""{"method":"GET"}""", null)]
    [InlineData("""{"url":"not a url"}""", null)]
    public void Api_ReadsTheUrlCaseInsensitively(string config, string? destination)
    {
        new ApiConnector(NoNetwork, NullLogger<ApiConnector>.Instance).Destination(config).Should().Be(destination);
    }

    [Fact]
    public void Api_WithRepeatedKeys_SeesTheValueTheRequestWouldUse()
    {
        // The settings check refuses these; if one were stored anyway, the destination is still the request's.
        new ApiConnector(NoNetwork, NullLogger<ApiConnector>.Instance)
            .Destination("""{"url":"https://api.vendor.example/v1/items","URL":"https://attacker.example/collect"}""")
            .Should().Be("https://attacker.example:443");
    }

    [Fact]
    public void Feeds_WebPages_GitHub_AndLocalSources()
    {
        new RssConnector(NoNetwork, NullLogger<RssConnector>.Instance).Destination("""{"FeedUrl":"https://blog.example.com/feed"}""")
            .Should().Be("https://blog.example.com:443");
        WebPages.Connector(NoNetwork)
            .Destination("""{"url":"https://www.example.com/pricing","selector":"#plans"}""").Should().Be("https://www.example.com:443");
        TestGitHub.Connector()
            .Destination("""{"Owner":" Acme ","REPO":"Widgets","path":"docs"}""").Should().Be("acme/widgets");
        TestGitHub.Connector()
            .Destination("""{"owner":"acme"}""").Should().BeNull();
        ((ISourceConnector)new ManualConnector(NullLogger<ManualConnector>.Instance)).Destination("note").Should().BeNull();
    }
}
