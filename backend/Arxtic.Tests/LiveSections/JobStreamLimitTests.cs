using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// A person can follow ten jobs and answers at once (CONTRACTS C11): the 11th is refused with 429 <c>rate-limited</c>, and
/// closing one makes room.
/// </summary>
public sealed class JobStreamLimitTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task TheEleventhStream_IsRefusedWith429_AnotherPersonsIsnt_AndClosingOneFreesASlot()
    {
        var document = await _h.CreateDocumentAsync();
        var section = (await _h.CreateSectionAsync(document, new { title = "Pricing", placement = new { wrapBlocks = _h.Collab.BlockIds(document) } }))
            .GetProperty("id").GetGuid();
        // Queued and never run here, so every stream stays open, polling.
        var job = new UpdateJob(JobKind.RunSection, section, TriggerType.Manual, DateTime.UtcNow, _h.Member.Id);
        _h.Jobs.Jobs.Add(job);
        var url = $"/api/jobs/{job.Id}/stream";
        var member = _h.As(_h.Member);
        var open = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var stream = await member.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
                stream.StatusCode.Should().Be(HttpStatusCode.OK, $"stream {i + 1} of 10");
                open.Add(stream);
            }

            var refused = await member.GetAsync(url);

            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("type").GetString().Should().Be("rate-limited");
            problem.GetProperty("retryAfter").GetInt32().Should().Be(5);

            using (var owners = await _h.As(_h.Owner).SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead))
                owners.StatusCode.Should().Be(HttpStatusCode.OK, "the cap is per person");

            open[0].Dispose();
            open.RemoveAt(0);
            HttpResponseMessage? again = null;
            for (var wait = 0; wait < 100 && again?.StatusCode != HttpStatusCode.OK; wait++)
            {
                again?.Dispose();
                await Task.Delay(100);
                again = await member.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
            }
            again!.StatusCode.Should().Be(HttpStatusCode.OK, "a stream the client closed gives its slot back");
            open.Add(again);
        }
        finally
        {
            foreach (var stream in open)
                stream.Dispose();
        }
    }
}
