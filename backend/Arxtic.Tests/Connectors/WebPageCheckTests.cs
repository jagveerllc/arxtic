using System.Net;
using System.Text;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>Checks of pages that are hostile, or that wait for their turn.</summary>
public class WebPageCheckTests
{
    [Fact]
    public async Task AHostilePage_FailsItsCheck_WithAReadableError()
    {
        var deep = "<html><body>" + string.Concat(Enumerable.Repeat("<div>", 50_000)) + "</body></html>";
        var check = new ConnectorCheck(WebPages.Connector(TestOutbound.On(new FakeHttpMessageHandler(_ => Http.Ok(deep)))), ConnectorType.WebPage,
            """{"url":"https://www.example.com/"}""");

        var result = await check.CheckAsync();

        result.Outcome.Should().Be(SourceCheckOutcome.Failed);
        result.Error.Should().Be("The page nests elements more than 512 levels deep, so its text isn't read.");
    }

    [Fact]
    public async Task WhenEveryExtractionSlotIsTaken_TheCheckIsBusy_AfterReleasingTheResponse_AndChangesNothing()
    {
        var gate = new WebPageExtractionGate(Options.Create(new SourcesOptions()));
        await gate.Slots.WaitAsync();
        const string page = "<html><body><article><h1>Plans</h1><p>Pro is $20 a month.</p></article></body></html>";
        var content = new TrackedContent(page);
        var responses = new Queue<HttpContent>([content, new StringContent(page, Encoding.UTF8, "text/html")]);
        var connector = new WebPageConnector(
            TestOutbound.On(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = responses.Dequeue() })),
            TestCredentials.App(), Options.Create(new SourcesOptions()), gate, NullLogger<WebPageConnector>.Instance) { SlotWait = TimeSpan.FromSeconds(2) };
        var check = new ConnectorCheck(connector, ConnectorType.WebPage, """{"url":"https://www.example.com/"}""");
        var dueBefore = check.Source.NextCheckAt;

        var pending = check.CheckAsync();
        await WaitUntil(() => content.Disposed);
        pending.IsCompleted.Should().BeFalse("the check is still waiting for a slot, with the response already released");
        var result = await pending;

        result.Outcome.Should().Be(SourceCheckOutcome.Busy);
        result.SnapshotId.Should().BeNull();
        result.Error.Should().Contain("busy");
        check.Snapshots.Snapshots.Should().BeEmpty("a busy check records nothing");
        check.Source.HealthStatus.Should().Be(HealthStatus.Unknown);
        check.Source.NextCheckAt.Should().Be(dueBefore, "it stays due");

        gate.Slots.Release();
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private sealed class TrackedContent(string html) : StringContent(html, Encoding.UTF8, "text/html")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
