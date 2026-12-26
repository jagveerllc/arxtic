using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Pipeline;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Retrieval;
using Arxtic.Application.Sources;
using Arxtic.Application.Workspaces;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Retrieval;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Retrieval;

/// <summary>
/// The EmbedSnapshot job (C43.3): the source's latest snapshot is chunked and embedded once per model and size, in
/// metered batches; too-small and partial snapshots are marked without a provider call; a refused budget or a workspace
/// without <c>ai</c> leaves it unembedded; a failed or unusable reply stores nothing.
/// </summary>
public class EmbedSnapshotJobTests
{
    private readonly User _owner = new("owner-sub", "Owner", "owner@example.com");
    private readonly InMemoryUserRepository _users;
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly InMemoryProjectRepository _projects = new();
    private readonly InMemorySourceRepository _sources = new();
    private readonly InMemorySourceSnapshotRepository _snapshots = new();
    private readonly InMemoryChunkStore _store = new();
    private readonly InMemoryJobRepository _jobs = new();
    private readonly RecordingUsageMeter _usage = new();
    private readonly StubEmbeddingClient _embeddings = new();
    private readonly Source _source;
    private readonly Guid _workspaceId;

    public EmbedSnapshotJobTests()
    {
        _users = new InMemoryUserRepository(_owner);
        _workspaceId = _workspaces.AddTeam("Acme", _owner.Id).Id;
        var project = new Project("Roadmap", _workspaceId, _owner.Id);
        _projects.Projects.Add(project);
        _source = new Source(project.Id, ConnectorType.WebPage, "Handbook", """{"url":"https://acme.example/handbook"}""");
        _sources.Sources.Add(_source);
    }

    /// <summary>Small chunks and a low minimum, so a few kilobytes make several batches.</summary>
    private static RetrievalOptions Opts(Action<RetrievalOptions>? more = null) => RetrievalTestOptions.On(o =>
    {
        o.ChunkTokens = 50;
        o.MinSourceTokens = 1000;
        more?.Invoke(o);
    });

    private static string LongText(int paragraphs = 200) =>
        string.Join("\n\n", Enumerable.Range(1, paragraphs).Select(i => $"Paragraph {i} of the handbook: the office, its people and its plans, number {i}."));

    private SourceSnapshot AddSnapshot(string text, DateTime? at = null)
    {
        var snapshot = SourceSnapshot.Succeeded(_source.Id, at ?? DateTime.UtcNow, text, "hash-" + Guid.NewGuid(), null, null, null, null);
        _snapshots.Snapshots.Add(snapshot);
        return snapshot;
    }

    private EmbedSnapshotJobHandler Handler(RetrievalOptions? options = null, TimeProvider? time = null) => new(
        _snapshots, _sources, _projects, _store, _embeddings,
        new EmbeddingMeter(
            new AiGenerationGate(_workspaces, _users, _usage, TimeProvider.System, NullLogger<AiGenerationGate>.Instance), _usage,
            Options.Create(options ?? Opts()), NullLogger<EmbeddingMeter>.Instance),
        Options.Create(options ?? Opts()), Options.Create(RetrievalTestOptions.Ai()),
        time ?? TimeProvider.System, NullLogger<EmbedSnapshotJobHandler>.Instance);

    private static UpdateJob Job(Guid snapshotId) => new(JobKind.EmbedSnapshot, snapshotId, TriggerType.Schedule, DateTime.UtcNow);

    [Fact]
    public async Task ALongSnapshot_IsChunkedAndEmbedded_InMeteredBatches()
    {
        var text = LongText();
        var snapshot = AddSnapshot(text);
        var handler = Handler();

        handler.CanRun(Job(snapshot.Id)).Should().BeTrue();
        await handler.RunAsync(Job(snapshot.Id), default);

        var chunks = _store.Chunks.OrderBy(c => c.ChunkIndex).ToList();
        chunks.Should().HaveCountGreaterThan(IEmbeddingClient.MaxInputs, "so the job needed two batches");
        string.Concat(chunks.Select(c => c.Text)).Should().Be(text);
        chunks.Should().OnlyContain(c => c.SnapshotId == snapshot.Id && c.SourceId == _source.Id && c.WorkspaceId == _workspaceId
                                         && c.Model == StubEmbeddingClient.ModelName && c.Dims == 768 && c.Embedding.Length == 768);
        var embedding = _store.Embeddings.Should().ContainSingle().Subject;
        embedding.Status.Should().Be(SnapshotEmbeddingStatus.Embedded);
        embedding.Chunks.Should().Be(chunks.Count);
        embedding.Tokens.Should().Be((long)_usage.Committed.Sum(c => c.Quantity));

        var key = _usage.Reserved[0].Operation;
        key.Should().StartWith($"embed:{snapshot.Id}:").And.EndWith(":0");
        Guid.TryParseExact(key.Split(':')[2], "N", out _).Should().BeTrue();
        _usage.Reserved.Select(r => r.Operation).Should().Equal(key, key[..^1] + "1");
        _usage.Reserved.Should().OnlyContain(r => r.WorkspaceId == "ws_acme" && r.AccountSub == _owner.Sub && r.Meter == "ai_tokens");
        _usage.Committed.Select(c => c.Operation).Should().Equal(_usage.Reserved.Select(r => r.Operation));
        _usage.Committed.Sum(c => c.Quantity).Should().Be(chunks.Sum(c => StubEmbeddingClient.Words(c.Text).Count));
        _embeddings.Queries.Should().BeEmpty();
        (await handler.GetWorkspaceIdAsync(Job(snapshot.Id), default)).Should().Be(_workspaceId);
    }

    [Fact]
    public async Task ANewerSnapshot_ReplacesTheOlderOnesChunks_AndANewModelEmbedsAgain()
    {
        var older = AddSnapshot(LongText(), DateTime.UtcNow.AddHours(-1));
        await Handler().RunAsync(Job(older.Id), default);
        var newer = AddSnapshot(LongText(100));

        await Handler().RunAsync(Job(newer.Id), default);
        _store.Chunks.Should().OnlyContain(c => c.SnapshotId == newer.Id);
        _store.Embeddings.Should().ContainSingle().Which.SnapshotId.Should().Be(newer.Id);

        var calls = _embeddings.Calls.Count;
        await Handler().RunAsync(Job(newer.Id), default);
        _embeddings.Calls.Count.Should().Be(calls, "it's embedded with this model already");

        _embeddings.Model = "nomic-embed-text";
        await Handler(Opts(o => o.Model = "nomic-embed-text")).RunAsync(Job(newer.Id), default);
        _store.Chunks.Should().OnlyContain(c => c.Model == "nomic-embed-text");
    }

    [Fact]
    public async Task AnOlderSnapshot_IsNotEmbedded()
    {
        var older = AddSnapshot(LongText(), DateTime.UtcNow.AddHours(-1));
        AddSnapshot(LongText(90));

        await Handler().RunAsync(Job(older.Id), default);

        _store.Embeddings.Should().BeEmpty();
        _embeddings.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task TooSmallAndPartial_AreMarked_WithoutAProviderCall()
    {
        var small = AddSnapshot("A short page.");
        await Handler().RunAsync(Job(small.Id), default);
        _store.Embeddings.Should().ContainSingle().Which.Status.Should().Be(SnapshotEmbeddingStatus.TooSmall);

        var large = AddSnapshot(LongText());
        await Handler(Opts(o => o.MaxChunksPerSnapshot = 10)).RunAsync(Job(large.Id), default);
        _store.Embeddings.Should().ContainSingle().Which.Should().BeEquivalentTo(new { SnapshotId = large.Id, Status = SnapshotEmbeddingStatus.Partial, Chunks = 0 });

        _store.Chunks.Should().BeEmpty();
        _embeddings.Calls.Should().BeEmpty();
        _usage.Reserved.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedBudget_OrNoAiFeature_LeavesItUnembedded()
    {
        var snapshot = AddSnapshot(LongText());
        _usage.Refuse = true;
        await Handler().RunAsync(Job(snapshot.Id), default);
        _store.Embeddings.Should().BeEmpty();
        _embeddings.Calls.Should().BeEmpty();

        _usage.Refuse = false;
        TestWorkspaces.SetPlan(_workspaces.Workspaces.Single(), TestWorkspaces.NoFeatures);
        await Handler().RunAsync(Job(snapshot.Id), default);
        _store.Embeddings.Should().BeEmpty();
        _embeddings.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailingProvider_ReleasesTheBatch_AndStoresNothing()
    {
        var snapshot = AddSnapshot(LongText());
        _embeddings.Fail = true;

        var act = () => Handler().RunAsync(Job(snapshot.Id), default);

        await act.Should().ThrowAsync<HttpRequestException>();
        _usage.Released.Should().ContainSingle();
        _usage.Committed.Should().BeEmpty();
        _store.Embeddings.Should().BeEmpty();
    }

    [Fact]
    public async Task AReplyOfAnotherSize_IsFree_AndMarkedFailed_UntilItsRetryTime()
    {
        var snapshot = AddSnapshot(LongText());
        _embeddings.ReplyDimensions = 1536;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);

        await Handler(time: clock).RunAsync(Job(snapshot.Id), default);

        Assert.Empty(_usage.Committed);
        _store.Chunks.Should().BeEmpty();
        var failed = _store.Embeddings.Should().ContainSingle().Subject;
        failed.Status.Should().Be(SnapshotEmbeddingStatus.Failed);
        failed.Failures.Should().Be(1);
        failed.RetryAt.Should().Be(clock.GetUtcNow().UtcDateTime + EmbedSnapshotJobHandler.FirstRetryDelay);

        // Queued again before its time (a run asked): no provider call.
        var calls = _embeddings.Calls.Count;
        await Handler(time: clock).RunAsync(Job(snapshot.Id), default);
        _embeddings.Calls.Should().HaveCount(calls);

        // After it, tried again; failing again waits twice as long.
        clock.Advance(EmbedSnapshotJobHandler.FirstRetryDelay);
        await Handler(time: clock).RunAsync(Job(snapshot.Id), default);
        _embeddings.Calls.Count.Should().BeGreaterThan(calls);
        var again = _store.Embeddings.Single();
        again.Failures.Should().Be(2);
        again.RetryAt.Should().Be(clock.GetUtcNow().UtcDateTime + 2 * EmbedSnapshotJobHandler.FirstRetryDelay);

        // Once the provider answers, it's embedded.
        _embeddings.ReplyDimensions = null;
        clock.Advance(2 * EmbedSnapshotJobHandler.FirstRetryDelay);
        await Handler(time: clock).RunAsync(Job(snapshot.Id), default);
        _store.Embeddings.Single().Status.Should().Be(SnapshotEmbeddingStatus.Embedded);
        _store.Chunks.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ARefusal_ReleasesTheBatch_AndIsMarkedFailed_WhileAnotherModelTriesAtOnce()
    {
        var snapshot = AddSnapshot(LongText());
        _embeddings.Refuse = true;

        await Handler().RunAsync(Job(snapshot.Id), default);

        _usage.Released.Should().ContainSingle();
        _usage.Committed.Should().BeEmpty();
        _store.Embeddings.Single().Status.Should().Be(SnapshotEmbeddingStatus.Failed);
        _store.Chunks.Should().BeEmpty();

        // A new model (the operator's fix) doesn't wait for the old one's retry time.
        _embeddings.Refuse = false;
        _embeddings.Model = "another-embed";
        await Handler().RunAsync(Job(snapshot.Id), default);
        _store.Embeddings.Single().Status.Should().Be(SnapshotEmbeddingStatus.Embedded);
    }

    [Fact]
    public void TheRetryDelay_Doubles_UpToADay()
    {
        EmbedSnapshotJobHandler.RetryDelay(1).Should().Be(TimeSpan.FromMinutes(15));
        EmbedSnapshotJobHandler.RetryDelay(3).Should().Be(TimeSpan.FromHours(1));
        EmbedSnapshotJobHandler.RetryDelay(8).Should().Be(TimeSpan.FromDays(1));
        EmbedSnapshotJobHandler.RetryDelay(1000).Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task Off_DoesNothing()
    {
        var snapshot = AddSnapshot(LongText());

        await Handler(new RetrievalOptions()).RunAsync(Job(snapshot.Id), default);

        _store.Embeddings.Should().BeEmpty();
        _embeddings.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AChangedCheck_QueuesTheNewSnapshot_AndAnUnchangedOneDoesNot()
    {
        var queue = new RecordingEmbeddingQueue();
        var checker = new ScriptedSourceChecker();
        var snapshot = AddSnapshot(LongText());
        var handler = new CheckSourceJobHandler(
            checker,
            new SectionChanges(new InMemoryLiveSectionRepository(new LiveSectionStore()), _snapshots, Options.Create(new LiveSectionsOptions()),
                TimeProvider.System, NullLogger<SectionChanges>.Instance),
            _sources, _projects, _jobs, NullLogger<CheckSourceJobHandler>.Instance, queue);
        var job = new UpdateJob(JobKind.CheckSource, _source.Id, TriggerType.Schedule, DateTime.UtcNow);

        checker.Returns(id => new SourceCheckResult(id, snapshot.Id, SourceCheckOutcome.Unchanged, snapshot.ContentHash, [], null));
        await handler.RunAsync(job, default);
        queue.Queued.Should().BeEmpty();

        checker.Always(id => new SourceCheckResult(id, snapshot.Id, SourceCheckOutcome.Changed, snapshot.ContentHash, [], null));
        await handler.RunAsync(job, default);
        queue.Queued.Should().Equal(snapshot.Id);
    }
}
