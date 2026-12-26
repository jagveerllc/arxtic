using Arxtic.Application.Retrieval;
using Arxtic.Application.Worker;
using Arxtic.Infrastructure.AI;
using Arxtic.Infrastructure.AI.Embeddings;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Retrieval;

public static class RetrievalServiceCollectionExtensions
{
    // A batch of 64 chunks can take a while on a local model server; the reply is at most 64 vectors.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);
    private const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Retrieval (<c>Retrieval:*</c>, CONTRACTS C43): its options and their check, the embedding client for the provider
    /// (a disabled one while retrieval is off), the chunk store, the retriever, the embedding job and the daily chunk
    /// pruning. The Retrieval DbContext itself is registered with the others (<c>AddArxticDatabase</c>).
    /// </summary>
    public static IServiceCollection AddRetrieval(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(RetrievalOptions.SectionName);
        var retrieval = section.Get<RetrievalOptions>() ?? new RetrievalOptions();
        var ai = configuration.GetSection(AiOptions.SectionName).Get<AiOptions>() ?? new AiOptions();

        services.AddOptions<RetrievalOptions>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RetrievalOptions>, RetrievalOptionsValidator>();

        switch (retrieval.IsActive(ai) ? retrieval.ProviderFor(ai) : null)
        {
            case AiProvider.OpenAI:
                services.AddHttpClient<IEmbeddingClient, OpenAiEmbeddingClient>(Configure);
                break;
            case AiProvider.Gemini or AiProvider.Vertex:
                services.AddHttpClient<IEmbeddingClient, GoogleEmbeddingClient>(Configure);
                break;
            default:
                services.AddSingleton<IEmbeddingClient, DisabledEmbeddingClient>();
                break;
        }

        services.AddSingleton<QueryEmbeddingCache>();
        services.AddScoped<EmbeddingMeter>();
        services.AddScoped<QueryEmbedder>();
        services.AddScoped<ISourceChunkStore, SourceChunkStore>();
        services.AddScoped<ISnapshotEmbeddingQueue, SnapshotEmbeddingQueue>();
        services.AddScoped<ISourceRetriever, SourceRetriever>();
        services.AddScoped<IJobHandler, EmbedSnapshotJobHandler>();
        services.AddSingleton<SourceChunkPruneClock>();
        services.AddScheduledSweep<SourceChunkPruneSweep>();
        return services;
    }

    private static void Configure(HttpClient client)
    {
        client.Timeout = RequestTimeout;
        client.MaxResponseContentBufferSize = MaxResponseBytes;
    }
}
