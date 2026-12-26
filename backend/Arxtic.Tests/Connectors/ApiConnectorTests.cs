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

public class ApiConnectorTests
{
    private const string Config = """{"url":"https://api.example.com/v1/rates","headers":{"Authorization":"Bearer secret-token","X-Team":"blue"}}""";

    private static ApiConnector Connector(FakeHttpMessageHandler handler) =>
        new(TestOutbound.On(() => handler), NullLogger<ApiConnector>.Instance);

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

    [Fact]
    public async Task ConfiguredHeaders_AreNotSentToARedirectTarget()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "api.example.com"
            ? Http.Redirect("https://elsewhere.example.net/rates")
            : Http.Ok("{}", "application/json"));

        await Connector(handler).FetchAsync(new Source(Guid.NewGuid(), ConnectorType.Api, "Rates", Config), null, CancellationToken.None);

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
