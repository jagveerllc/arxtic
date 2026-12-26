using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Tools;
using Arxtic.Application.Usage;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using Arxtic.Tests.Tools;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Assistant;

/// <summary>
/// The API in memory for the assistant (<see cref="ToolsHarness"/>: Acme with Owner, Admin, Member, Viewer; Other with
/// Otto; the fake collab service), AI on with a scripted model, and a recording usage meter.
/// </summary>
public sealed class AssistantApiHarness : IAsyncDisposable
{
    public ScriptedAiClient Ai { get; } = new();
    public RecordingUsageMeter Usage => Live.Factory.Usage;
    public ToolsHarness Tools { get; }

    /// <param name="ai">Turns AI on (an OpenAI-compatible provider nobody calls; the scripted model answers).</param>
    public AssistantApiHarness(Dictionary<string, string?>? settings = null, bool ai = true, IAiClient? model = null)
    {
        EditProposer.RetryDelay = TimeSpan.Zero;
        Tools = new ToolsHarness(ai ? LiveSectionsApiHarness.WithAi(settings) : settings, services =>
        {
            services.AddSingleton<IAiClient>(model ?? Ai);
        });
    }

    public LiveSectionsApiHarness Live => Tools.Live;
    public LiveCollabClient Collab => Tools.Collab;
    public InMemoryAssistantRunRepository Runs => Live.Factory.AssistantRuns;
    public User Owner => Tools.Owner;
    public User Member => Tools.Member;
    public User Viewer => Tools.Viewer;
    public User Outsider => Tools.Outsider;

    public HttpClient As(User user) => Live.As(user);

    /// <summary>A document in Acme by the Owner, one block per line.</summary>
    public Task<Guid> DocumentAsync(string markdown = "# Pricing\nStarter is $12\nPro is $30") => Tools.DocumentAsync(markdown);

    /// <summary>A web page source of the Roadmap project whose latest snapshot holds <paramref name="text"/>.</summary>
    public Source SourceSaying(string text, string name = "Pricing page")
    {
        var source = Live.AddSource(name);
        Live.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, text, "hash", null, null, null, null));
        return source;
    }

    public Task<HttpResponseMessage> AskAsync(User user, Guid documentId, object body) =>
        As(user).PostAsJsonAsync(Live.Url($"documents/{documentId}/assistant"), body);

    /// <summary>Starts a request and expects 202; its run's ID.</summary>
    public async Task<Guid> StartAsync(User user, Guid documentId, object body)
    {
        var response = await AskAsync(user, documentId, body);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetGuid();
    }

    public async Task<JsonElement> GetRunAsync(User user, Guid runId)
    {
        var response = await As(user).GetAsync(Live.Url($"assistant/runs/{runId}"));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The run once it has finished.</summary>
    public async Task<JsonElement> WaitAsync(User user, Guid runId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var run = await GetRunAsync(user, runId);
            if (run.GetProperty("status").GetString() != "Running")
                return run;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {runId} is still running.");
            await Task.Delay(20);
        }
    }

    /// <summary>Starts a request and waits for it to finish.</summary>
    public async Task<JsonElement> RunAsync(User user, Guid documentId, object body) => await WaitAsync(user, await StartAsync(user, documentId, body));

    public static object Tool(string tool, object? args = null) => new { kind = "tool", tool, args = args ?? new { } };

    public ValueTask DisposeAsync() => Tools.DisposeAsync();
}
