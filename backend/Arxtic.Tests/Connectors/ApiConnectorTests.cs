using System.Net;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Connectors;

public class ApiConnectorTests
{
    private const string Config = """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer secret-token","X-Team":"blue"}}""";

    private static ApiConnector Connector(FakeHttpMessageHandler handler) =>
        TestApi.Connector(TestOutbound.On(() => handler));

    [Fact]
    public async Task Changed_ThenNotModified_ThenUnchangedByHash_ThenChanged()
    {
        var responses = new Queue<HttpResponseMessage>([
            Http.Ok("""{"usd":1.0,"eur":0.92}""", "application/json", etag: "\"r1\"", lastModified: "Mon, 02 Nov 2026 12:00:00 GMT"),
            Http.Status(HttpStatusCode.NotModified),
            Http.Ok("""{"usd":1.0,"eur":0.92}""", "application/json"),
            Http.Ok("""{"usd":1.0,"eur":0.93}""", "application/json")]);
        var handler = new FakeHttpMessageHandler(_ => responses.Dequeue());
        var check = new ConnectorCheck(Connector(handler), ConnectorType.Api, Config);

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        handler.Requests[1].Header("If-None-Match").Should().Be("\"r1\"");
        handler.Requests[1].Header("If-Modified-Since").Should().Be("Mon, 02 Nov 2026 12:00:00 GMT");
        handler.Requests.Should().OnlyContain(r => r.Header("Authorization") == "Bearer secret-token");
    }

    [Fact]
    public async Task Failed_OnAServerError()
    {
        var check = new ConnectorCheck(Connector(new FakeHttpMessageHandler(_ => Http.Status(HttpStatusCode.ServiceUnavailable))),
            ConnectorType.Api, Config);

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("The source has a problem of its own right now (503).");
    }

    [Theory]
    [InlineData("https://api.example.com/v1/rates", "needs an address")]
    [InlineData("""{"method":"GET"}""", "address")]
    [InlineData("""{"url":"file:///etc/passwd"}""", "http")]
    [InlineData("""{"url":"https://api.example.com/","method":"DELETE"}""", "GET or HEAD")]
    [InlineData("""{"url":"http://api.example.com/","headers":{"X-Key":"k"}}""", "sent headers")]
    [InlineData("""{"url":"https://api.example.com/","headers":{"Host":"metadata.internal"}}""", "Host can't be set")]
    [InlineData("""{"url":"https://api.example.com/","headers":{"content-length":"0"}}""", "content-length can't be set")]
    [InlineData("""{"url":"https://api.example.com/","headers":{"X Key":"k"}}""", "letters, digits and hyphens")]
    [InlineData("""{"url":"https://api.example.com/","headers":{"X-Key":"s3cret\r\nX-Other: 1"}}""", "in one line")]
    public async Task SettingsThatCouldNotBeSent_AreRefused_WhenTheyAreSavedAndWhenTheSourceIsRead(string config, string says)
    {
        var connector = Connector(new FakeHttpMessageHandler(_ => throw new InvalidOperationException("No requests here.")));

        connector.ValidateConfig(config).Should().Contain(says).And.NotContain("s3cret");

        // Settings from before a rule was made.
        var source = new Source(Guid.NewGuid(), ConnectorType.Api, "Rates", config).Sealed();
        await connector.Awaiting(c => c.FetchAsync(source, null, CancellationToken.None)).Should().ThrowAsync<SourceReadException>();
    }

    [Theory]
    [InlineData("""{"url":"https://api.example.com/v1/rates"}""")]
    [InlineData("""{"url":"http://api.example.com/v1/rates","method":"head"}""")]
    [InlineData("""{"URL":"https://api.example.com/","method":"","headers":{"Accept":"application/json","X-Key":null}}""")]
    public void SettingsOfAnOrdinaryApi_AreFine(string config) =>
        Connector(new FakeHttpMessageHandler(_ => Http.Ok("{}", "application/json"))).ValidateConfig(config).Should().BeNull();

    [Fact]
    public async Task HeadersThatCanNoLongerBeRead_AreNamed_AndNothingIsSent()
    {
        var handler = new FakeHttpMessageHandler(_ => Http.Ok("{}", "application/json"));
        var source = new Source(Guid.NewGuid(), ConnectorType.Api, "Rates", Config);

        var read = () => Connector(handler).FetchAsync(source, null, CancellationToken.None);

        (await read.Should().ThrowAsync<SourceReadException>()).Which.Message.Should().Contain("Authorization, X-Team").And.NotContain("secret-token");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfiguredHeaders_AreNotSentToARedirectTarget()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "api.example.com"
            ? Http.Redirect("https://elsewhere.example.net/rates")
            : Http.Ok("{}", "application/json"));

        await Connector(handler).FetchAsync(new Source(Guid.NewGuid(), ConnectorType.Api, "Rates", Config).Sealed(), null, CancellationToken.None);

        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].Header("Authorization").Should().Be("Bearer secret-token");
        handler.Requests[1].Header("Authorization").Should().BeNull();
        handler.Requests[1].Header("X-Team").Should().BeNull();
    }

    [Fact]
    public async Task AHeadSource_UsesItsValidatorHeadersAsText()
    {
        var handler = new FakeHttpMessageHandler(_ => Http.Ok("", "application/zip", etag: "\"build-41\""));
        var source = new Source(Guid.NewGuid(), ConnectorType.Api, "Build", """{"url":"https://dl.example.com/app.zip","method":"HEAD"}""");

        var fetch = await Connector(handler).FetchAsync(source, null, CancellationToken.None);

        handler.Requests.Single().Method.Should().Be(HttpMethod.Head);
        fetch.Text.Should().Contain("ETag: \"build-41\"").And.Contain("Content-Type: application/zip");
    }
}
