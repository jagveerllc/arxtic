using Arxtic.Application.Assistant;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Tools;
using Arxtic.Application.Usage;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.LiveSections;
using Arxtic.Tests.Tools;
using FluentAssertions;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Retrieval;

/// <summary>
/// The assistant's <c>read_source</c> with retrieval (C43.4, C26): with a query, a long source's first part is the
/// passages most relevant to it, and nobody is charged for the query; without a query, with a short source, a failing
/// provider or retrieval off, the part is cut as before.
/// </summary>
public sealed class ReadSourceRetrievalTests : IAsyncDisposable
{
    private const string Answer = "Acme pricing: the Starter plan is fifteen dollars per month for up to three seats.";

    private readonly InMemoryChunkStore _store;
    private readonly StubEmbeddingClient _embeddings = new();
    private readonly RecordingUsageMeter _usage = new();
    private readonly RecordingEmbeddingQueue _queue = new();
    private readonly ToolsHarness _t;

    public ReadSourceRetrievalTests()
    {
        _store = new InMemoryChunkStore();
        _t = new ToolsHarness(
            LiveSectionsApiHarness.WithAi(new() { ["Retrieval:Enabled"] = "true", ["Retrieval:Model"] = StubEmbeddingClient.ModelName }),
            services =>
            {
                services.AddSingleton<ISourceChunkStore>(_store);
                services.AddSingleton<IEmbeddingClient>(_embeddings);
                services.AddSingleton<IUsageMeter>(_usage);
                services.AddSingleton<ISnapshotEmbeddingQueue>(_queue);
            });
    }

    public ValueTask DisposeAsync() => _t.DisposeAsync();

    private static string LongText() => string.Join("\n\n", Enumerable.Range(1, 400).Select(i =>
        i == 250 ? Answer : $"Note {i}: our office in town {i} hosts gardening and chess workshops on weekends."));

    private async Task<(Guid Document, Source Source, SourceSnapshot Snapshot)> LongSourceAsync(bool embed = true)
    {
        var document = await _t.DocumentAsync();
        var source = _t.Live.AddSource();
        var snapshot = SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, LongText(), "hash", null, null, null, null);
        _t.Live.Snapshots.Snapshots.Add(snapshot);
        if (embed)
        {
            _store.WorkspaceId = _t.Acme.Id;
            await _store.EmbedAsync(source.Id, snapshot.Id, snapshot.Text!, _embeddings, chunkTokens: 50);
        }
        return (document, source, snapshot);
    }

    private ToolCaller Assistant => _t.Caller(_t.Member, ToolScope.Read, client: ToolClient.Assistant);

    [Fact]
    public async Task WithAQuery_ALongSourcesFirstPart_IsTheRelevantPassages_AndWhoAskedPaysForTheQuery()
    {
        var (document, source, snapshot) = await LongSourceAsync();

        var part = await _t.CallAsync(Assistant, "read_source",
            new { documentId = document, sourceId = source.Id, maxChars = 5000, query = "What does the Starter plan cost per month?" });

        part.Structured.GetProperty("retrieved").GetBoolean().Should().BeTrue();
        var text = part.Structured.GetProperty("text").GetString()!;
        text.Should().Contain(Answer);
        text.Length.Should().BeLessThanOrEqualTo(5000);
        foreach (var passage in text.Split(SourceRetriever.Separator))
            snapshot.Text.Should().Contain(passage);
        part.Structured.GetProperty("offset").GetInt32().Should().Be(0);
        part.NextCursor.Should().Be("0", "the whole text reads from its start");

        _usage.Reserved.Should().ContainSingle().Which.AccountSub.Should().Be(_t.Member.Sub);
        _usage.Committed.Should().ContainSingle();

        var whole = await _t.CallAsync(Assistant, "read_source",
            new { documentId = document, sourceId = source.Id, maxChars = 5000, cursor = "0", query = "Starter plan" });
        whole.Structured.GetProperty("retrieved").GetBoolean().Should().BeFalse();
        whole.Structured.GetProperty("text").GetString().Should().StartWith("Note 1: ");
    }

    [Fact]
    public async Task TheAssistantsReader_PassesTheQuery()
    {
        var (document, source, _) = await LongSourceAsync();
        await using var scope = _t.Live.Factory.Services.CreateAsyncScope();
        IAssistantReader reader = new ToolAssistantReader(scope.ServiceProvider.GetRequiredService<IToolRegistry>(), Assistant);

        var retrieved = await reader.ReadSourceAsync(document, source.Id, null, 5000, "Starter plan per month", default);
        var cut = await reader.ReadSourceAsync(document, source.Id, null, 5000, default);

        retrieved.Text.Should().Contain(Answer);
        cut.Text.Should().StartWith("Note 1: ").And.NotContain(Answer);
    }

    [Fact]
    public async Task WithoutAQuery_OrWithAFailingProvider_ThePartIsCutAsBefore()
    {
        var (document, source, _) = await LongSourceAsync();

        var plain = await _t.CallAsync(Assistant, "read_source", new { documentId = document, sourceId = source.Id, maxChars = 5000 });
        _embeddings.Fail = true;
        var failed = await _t.CallAsync(Assistant, "read_source",
            new { documentId = document, sourceId = source.Id, maxChars = 5000, query = "Starter plan per month" });

        foreach (var part in new[] { plain, failed })
        {
            part.Structured.GetProperty("retrieved").GetBoolean().Should().BeFalse();
            part.Structured.GetProperty("text").GetString().Should().StartWith("Note 1: ");
            part.NextCursor.Should().NotBeNull().And.NotBe("0");
        }
    }

    [Fact]
    public async Task NotEmbeddedYet_IsCutAsBefore_AndQueuesTheSnapshot()
    {
        var (document, source, snapshot) = await LongSourceAsync(embed: false);

        var part = await _t.CallAsync(Assistant, "read_source",
            new { documentId = document, sourceId = source.Id, maxChars = 5000, query = "Starter plan per month" });

        part.Structured.GetProperty("retrieved").GetBoolean().Should().BeFalse();
        _queue.Queued.Should().Equal(snapshot.Id);
    }

    [Fact]
    public async Task Off_AQueryChangesNothing()
    {
        await using var off = new ToolsHarness(LiveSectionsApiHarness.WithAi(), services => services.AddSingleton<IEmbeddingClient>(_embeddings));
        var document = await off.DocumentAsync();
        var source = off.Live.AddSource();
        off.Live.Snapshots.Snapshots.Add(SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, LongText(), "hash", null, null, null, null));
        var caller = off.Caller(off.Member, ToolScope.Read, client: ToolClient.Assistant);

        var withQuery = await off.CallAsync(caller, "read_source", new { documentId = document, sourceId = source.Id, maxChars = 5000, query = "Starter" });
        var without = await off.CallAsync(caller, "read_source", new { documentId = document, sourceId = source.Id, maxChars = 5000 });

        withQuery.Structured.GetRawText().Should().Be(without.Structured.GetRawText());
        _embeddings.Calls.Should().BeEmpty();
    }
}
