using Arxtic.Application.Retrieval;
using Arxtic.Domain.Retrieval;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Database;
using Arxtic.Infrastructure.Retrieval;
using Arxtic.Infrastructure.Sources;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Retrieval;

/// <summary>
/// The Retrieval context on a real PostgreSQL (C43.2): chunks round-trip and are ranked, and pruning follows the snapshots.
/// </summary>
public class PostgresRetrievalTests
{
    private readonly StubEmbeddingClient _embeddings = new();

    [PostgresFact]
    public async Task Chunks_RoundTrip_AndArePruned_WithTheirSnapshots()
    {
        await using var database = TemporaryDatabase.Create();
        await using var services = await MigratedAsync(database);
        await using var scope = services.CreateAsyncScope();
        var sources = scope.ServiceProvider.GetRequiredService<SourcesDbContext>();
        var source = new Source(Guid.NewGuid(), ConnectorType.WebPage, "Handbook", """{"url":"https://acme.example"}""");
        var snapshot = SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow, Text(), "hash", null, null, null, null);
        sources.Add(source);
        sources.Add(snapshot);
        await sources.SaveChangesAsync();
        var store = new SourceChunkStore(scope.ServiceProvider.GetRequiredService<RetrievalDbContext>());

        await SaveAsync(store, source.Id, snapshot.Id);
        var gone = Guid.NewGuid();
        await SaveAsync(store, Guid.NewGuid(), gone);

        var embedding = await store.GetEmbeddingAsync(snapshot.Id, default);
        embedding.Should().NotBeNull();
        embedding!.Matches(StubEmbeddingClient.ModelName, 768).Should().BeTrue();
        var query = StubEmbeddingClient.Embed("Starter plan price per month", 768);
        var nearest = await store.NearestAsync(snapshot.Id, query, 3, default);
        nearest.Should().HaveCount(3);
        nearest[0].Text.Should().Contain("Starter plan");
        nearest.Should().BeInDescendingOrder(c => c.Score);

        (await store.PruneAsync(default)).Should().BeGreaterThan(0);
        (await database.ScalarAsync($"SELECT count(*) FROM source_chunks WHERE snapshot_id = '{gone}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM snapshot_embeddings WHERE snapshot_id = '{gone}'")).Should().Be(0);
        (await database.ScalarAsync($"SELECT count(*) FROM source_chunks WHERE snapshot_id = '{snapshot.Id}'")).Should().BeGreaterThan(0);

        // A newer snapshot's embedding replaces the older one's chunks.
        var newer = SourceSnapshot.Succeeded(source.Id, DateTime.UtcNow.AddMinutes(1), Text(), "hash-2", null, null, null, null);
        sources.Add(newer);
        await sources.SaveChangesAsync();
        await SaveAsync(store, source.Id, newer.Id);
        (await database.ScalarAsync($"SELECT count(DISTINCT snapshot_id) FROM source_chunks WHERE source_id = '{source.Id}'")).Should().Be(1);
        (await store.GetEmbeddingAsync(snapshot.Id, default)).Should().BeNull();

        // Deleting the source deletes its snapshots, and the next prune its chunks.
        sources.Remove(source);
        await sources.SaveChangesAsync();
        await store.PruneAsync(default);
        (await database.ScalarAsync("SELECT count(*) FROM source_chunks")).Should().Be(0);
        (await database.ScalarAsync("SELECT count(*) FROM snapshot_embeddings")).Should().Be(0);
    }

    private static string Text() => string.Join("\n\n",
        "Acme handbook. Offices, people and plans.",
        "The Starter plan price is fifteen dollars per month for three seats.",
        "The Scale plan costs sixty dollars a month for up to fifty seats.",
        "Holidays: the offices close on public holidays.",
        "Careers: we hire engineers, designers and writers.");

    private async Task SaveAsync(SourceChunkStore store, Guid sourceId, Guid snapshotId)
    {
        var chunks = SourceChunker.Split(Text(), 10);
        var vectors = new List<byte[]>();
        foreach (var part in chunks.Chunk(IEmbeddingClient.MaxInputs))
            vectors.AddRange((await _embeddings.EmbedAsync(part.Select(c => c.Input).ToList(), null, default)).Vectors);
        var now = DateTime.UtcNow;
        await store.SaveAsync(
            new SnapshotEmbedding(snapshotId, sourceId, Guid.NewGuid(), SnapshotEmbeddingStatus.Embedded, _embeddings.Model, 768, chunks.Count, 0, now),
            chunks.Select((c, i) => new SourceChunk(sourceId, snapshotId, Guid.NewGuid(), c.Index, c.Start, c.Text, c.TokenEstimate, _embeddings.Model, vectors[i], now))
                .ToList(),
            default);
    }

    private static async Task<ServiceProvider> MigratedAsync(TemporaryDatabase database)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = database.ConnectionString,
            ["Ai:Provider"] = "openai", ["Ai:BaseUrl"] = "http://stub-model:8080/v1",
            ["Retrieval:Enabled"] = "true", ["Retrieval:Model"] = StubEmbeddingClient.ModelName
        }).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddArxticDatabase(configuration);
        Arxtic.Infrastructure.AI.AiServiceCollectionExtensions.AddArxticAi(services, configuration);
        services.AddRetrieval(configuration);
        var provider = services.BuildServiceProvider();
        await database.MigrateAsync();
        return provider;
    }
}
