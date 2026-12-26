using Arxtic.Application.Retrieval;
using Arxtic.Domain.Retrieval;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Retrieval;

public class SourceRetrieverTests
{
    private static readonly Guid SourceId = Guid.NewGuid();
    private static readonly Guid SnapshotId = Guid.NewGuid();

    private readonly StubEmbeddingClient _embeddings = new();
    private readonly EmbeddingBill _bill = new();
    private readonly InMemoryChunkStore _store;
    private readonly RecordingEmbeddingQueue _queue = new();
    private readonly QueryEmbeddingCache _cache = new();

    public SourceRetrieverTests() => _store = new() { WorkspaceId = _bill.Workspace.Id };

    private Guid Asker => _bill.Member.Id;

    private SourceRetriever Retriever(RetrievalOptions? options = null, AiOptions? ai = null) =>
        new(Options.Create(options ?? RetrievalTestOptions.On()), Options.Create(ai ?? RetrievalTestOptions.Ai()), _embeddings, _store, Queries(), _queue,
            NullLogger<SourceRetriever>.Instance);

    private QueryEmbedder Queries() => new(_embeddings, _cache, _bill.Meter(), NullLogger<QueryEmbedder>.Instance);

    private static string Text() => string.Join("\n\n", Enumerable.Range(1, 30).Select(i => i switch
    {
        7 => "The Starter plan costs fifteen dollars a month and includes three seats.",
        19 => "The Scale plan costs sixty dollars a month for up to fifty seats.",
        _ => $"Section {i} is about office locations, holidays, careers and the press kit, number {i}."
    }));

    [Fact]
    public async Task Embedded_GivesTheMostRelevantPassages_InSourceOrder()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);

        var result = await Retriever(RetrievalTestOptions.On(o => o.TopK = 2)).RetrieveAsync(SnapshotId, "Scale plan Starter plan dollars month seats", 10_000, Asker, default);

        result.Should().NotBeNull();
        result!.Select(p => p.Text).Should().Equal(
            "The Starter plan costs fifteen dollars a month and includes three seats.",
            "The Scale plan costs sixty dollars a month for up to fifty seats.");
        result.Should().BeInAscendingOrder(p => p.ChunkIndex);
        foreach (var passage in result)
            Text().Substring(passage.Start, passage.Length).Should().Be(passage.Text);
        _embeddings.Queries.Should().ContainSingle();
    }

    [Fact]
    public async Task TheSameQuery_IsEmbeddedOnce_WithinTheHour()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);
        var calls = _embeddings.Calls.Count;

        var first = await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default);
        var second = await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default);

        _embeddings.Calls.Count.Should().Be(calls + 1);
        second.Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task Passages_FitTheBudget_CountingSeparators()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);

        var result = await Retriever().RetrieveAsync(SnapshotId, "plan costs dollars month seats", 160, Asker, default);

        var joined = string.Join(SourceRetriever.Separator, result!.Select(p => p.Text));
        joined.Length.Should().BeLessThanOrEqualTo(160);
        result.Should().NotBeEmpty();
    }

    [Fact]
    public void AdjacentChunks_AreOnePassage_Verbatim()
    {
        const string text = "Alpha one.\n\nBeta two.\n\nGamma three.\n\nDelta four.";
        var chunks = SourceChunker.Split(text, 3);
        chunks.Should().HaveCount(4);
        double[] scores = [0.7, 0.1, 0.9, 0.8];
        var ranked = chunks.Select(c => new ScoredChunk(c.Index, c.Start, c.Length, c.Text, scores[c.Index]))
            .OrderByDescending(c => c.Score).Take(3).ToList();

        var passages = SourceRetriever.Fit(ranked, 1000);

        passages.Select(p => p.Text).Should().Equal("Alpha one.", "Gamma three.\n\nDelta four.");
        passages[1].Score.Should().Be(0.9);
        foreach (var passage in passages)
            text.Substring(passage.Start, passage.Length).Should().Be(passage.Text);
    }

    [Fact]
    public async Task NotEmbeddedYet_FallsBack_AndQueuesTheSnapshot()
    {
        var result = await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default);

        result.Should().BeNull();
        _queue.Queued.Should().Equal(SnapshotId);
    }

    [Theory]
    [InlineData("another-model", 768)]
    [InlineData(StubEmbeddingClient.ModelName, 256)]
    public async Task AnotherModelOrSize_FallsBack_AndEmbedsAgain(string model, int dims)
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), new StubEmbeddingClient(model, dims), chunkTokens: 20);

        var result = await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default);

        result.Should().BeNull();
        _queue.Queued.Should().Equal(SnapshotId);
    }

    [Theory]
    [InlineData(SnapshotEmbeddingStatus.Partial)]
    [InlineData(SnapshotEmbeddingStatus.TooSmall)]
    public async Task PartialOrTooSmall_FallsBack_WithoutQueuing(SnapshotEmbeddingStatus status)
    {
        _store.Embeddings.Add(new SnapshotEmbedding(SnapshotId, SourceId, Guid.Empty, status, _embeddings.Model, _embeddings.Dimensions, 0, 0, DateTime.UtcNow));

        (await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        _queue.Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedEmbedding_FallsBack_QueuingItOnlyOnceItsRetryTimeHasCome()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow().UtcDateTime;
        _store.Embeddings.Add(SnapshotEmbedding.Failed(SnapshotId, SourceId, Guid.Empty, _embeddings.Model, _embeddings.Dimensions, 0, 1,
            now.AddMinutes(15), now));
        var retriever = new SourceRetriever(Options.Create(RetrievalTestOptions.On()), Options.Create(RetrievalTestOptions.Ai()), _embeddings, _store,
            Queries(), _queue, NullLogger<SourceRetriever>.Instance, clock);

        (await retriever.RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        _queue.Queued.Should().BeEmpty("it failed a moment ago");

        clock.Advance(TimeSpan.FromMinutes(15));
        (await retriever.RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        _queue.Queued.Should().Equal(SnapshotId);
    }

    [Fact]
    public async Task AFailingProvider_FallsBack()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);
        _embeddings.Fail = true;

        (await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        _bill.Usage.Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task ASlowProvider_IsNotWaitedFor()
    {
        _embeddings.Delay = TimeSpan.FromSeconds(30);
        var queries = new QueryEmbedder(_embeddings, _cache, _bill.Meter(), NullLogger<QueryEmbedder>.Instance) { Timeout = TimeSpan.FromMilliseconds(200) };
        var watch = System.Diagnostics.Stopwatch.StartNew();

        (await queries.EmbedAsync(_bill.Workspace.Id, Asker, "Starter plan", default)).Should().BeNull();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        Queries().Timeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task WhoAsks_IsChargedOnce_AtTheEmbeddingModelsWeight()
    {
        var queries = new QueryEmbedder(
            _embeddings, _cache, _bill.Meter(RetrievalTestOptions.On(o => o.UsageMultiplier = 0.5m)), NullLogger<QueryEmbedder>.Instance);

        (await queries.EmbedAsync(_bill.Workspace.Id, Asker, "what does the Starter plan cost", default)).Should().NotBeNull();
        (await queries.EmbedAsync(_bill.Workspace.Id, _bill.Owner.Id, "what does the Starter plan cost", default)).Should().NotBeNull("it is cached");

        var held = _bill.Usage.Reserved.Should().ContainSingle().Subject;
        (held.AccountSub, held.Meter, held.Quantity).Should().Be((_bill.Member.Sub, "ai_tokens", 4m), "31 characters are about 8 tokens");
        _bill.Usage.Committed.Should().ContainSingle().Which.Quantity.Should().Be(3, "the provider counted 6");
    }

    [Fact]
    public async Task WithNoUsageLeft_NothingIsAsked()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);
        _bill.Usage.Refuse = true;

        (await Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        _embeddings.Queries.Should().BeEmpty();
    }

    [Fact]
    public async Task Off_OrWithoutAQuery_AnswersNothing()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);
        var calls = _embeddings.Calls.Count;

        (await Retriever(new RetrievalOptions()).RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        (await Retriever(ai: new AiOptions()).RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, default)).Should().BeNull();
        (await Retriever().RetrieveAsync(SnapshotId, "  ", 2000, Asker, default)).Should().BeNull();
        Retriever(new RetrievalOptions()).Enabled.Should().BeFalse();
        _embeddings.Calls.Count.Should().Be(calls);
    }

    [Fact]
    public async Task TheCallersCancel_IsNotSwallowed()
    {
        await _store.EmbedAsync(SourceId, SnapshotId, Text(), _embeddings, chunkTokens: 20);
        _embeddings.Delay = TimeSpan.FromSeconds(30);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => Retriever().RetrieveAsync(SnapshotId, "Starter plan", 2000, Asker, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
