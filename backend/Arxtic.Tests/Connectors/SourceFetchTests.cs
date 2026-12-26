using System.Diagnostics;
using Arxtic.Application.Connectors;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>Fetching a source has a deadline, so that one that hangs doesn't hold the worker.</summary>
public class SourceFetchTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);

    // Well past every limit below; without them the request would run until this cancels it.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task CancelsAConnectorAtTheDeadline()
    {
        var stopwatch = Stopwatch.StartNew();

        var act = () => SourceFetch.FetchAsync(new HangingConnector(), Source(), null, TimeSpan.FromMilliseconds(300), CancellationToken.None);

        (await act.Should().ThrowAsync<SourceReadException>()).Which.Message.Should().Contain("longer than 0.3 seconds");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShutdownStillPropagatesAsACancellation()
    {
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var act = () => SourceFetch.FetchAsync(new HangingConnector(), Source(), null, Backstop, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReturnsTheContentInTime()
    {
        var payload = await SourceFetch.FetchAsync(new HangingConnector(fetchDelay: TimeSpan.Zero), Source(), null, Short, CancellationToken.None);

        payload.Text.Should().Be("fetched");
    }

    [Fact]
    public async Task GitHubRepoFetch_AtTheDeadline_FailsInsteadOfReturningPartialContent()
    {
        // The tree answers at once and every file hangs. The connector skips files that fail, but a cancelled
        // token must end the fetch rather than skip all the rest and report the partial result as a success.
        var github = TestGitHub.Connector(new GitHubTreeThenHangingBlobs());
        var source = new Source(Guid.NewGuid(), ConnectorType.GitHub, "Repo", """{"owner":"o","repo":"r","mode":"repo"}""");

        var act = () => SourceFetch.FetchAsync(github, source, null, TimeSpan.FromMilliseconds(500), CancellationToken.None).WaitAsync(Backstop);

        await act.Should().ThrowAsync<SourceReadException>();
    }

    private sealed class GitHubTreeThenHangingBlobs : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/git/trees/"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"tree":[{"type":"blob","path":"a.md","sha":"1","size":10},{"type":"blob","path":"b.md","sha":"2","size":10}]}
                        """)
                };
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static Source Source() => new(Guid.NewGuid(), ConnectorType.Api, "Slow API", """{"url":"https://slow.example"}""");

    /// <summary>Waits <c>fetchDelay</c> (forever by default) on its token before returning.</summary>
    private sealed class HangingConnector(TimeSpan? fetchDelay = null) : ISourceConnector
    {
        public async Task<ConnectorFetch> FetchAsync(Source source, ConnectorValidators? previous, CancellationToken cancellationToken)
        {
            await Task.Delay(fetchDelay ?? Timeout.InfiniteTimeSpan, cancellationToken);
            return ConnectorFetch.Content("fetched", "text/plain");
        }

        public Task<HealthStatus> CheckHealthAsync(Source source, CancellationToken cancellationToken) =>
            Task.FromResult(HealthStatus.Healthy);
    }
}
