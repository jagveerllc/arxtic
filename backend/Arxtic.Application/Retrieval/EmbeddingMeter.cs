using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// What a workspace pays for embeddings (CONTRACTS C43.3): <c>ai_tokens</c>, as for any AI work, weighed by
/// <c>Retrieval:UsageMultiplier</c>, because an embedding model costs less than one that writes.
/// </summary>
public sealed class EmbeddingMeter(
    AiGenerationGate gate, IUsageMeter usage, IOptions<RetrievalOptions> options, ILogger<EmbeddingMeter> logger)
{
    /// <summary>
    /// Holds usage for about <paramref name="tokens"/> tokens, charged to <paramref name="userId"/> or an Owner
    /// (<see cref="AiGenerationGate"/>). Null when the workspace can't pay now: whoever asks does without, as search does
    /// by looking for words only.
    /// </summary>
    public async Task<EmbeddingHold?> HoldAsync(Guid workspaceId, Guid? userId, long tokens, string operation, CancellationToken ct)
    {
        try
        {
            var scope = await gate.AuthorizeAsync(workspaceId, operation, userId, ct);
            var weight = options.Value.UsageMultiplier;
            var hold = await usage.ReserveTokensAsync(scope.Workspace, scope.AttributedTo.Sub, EmbeddingHold.Weigh(tokens, weight), operation, ct);
            return new EmbeddingHold(hold, tokens, weight);
        }
        catch (Exception ex) when (ex is ProblemException or GenerationSkippedException)
        {
            logger.LogInformation("Nothing is embedded for {Operation} in workspace {WorkspaceId}: {Reason}", operation, workspaceId, ex.Message);
            return null;
        }
    }
}

/// <summary>Usage held for embeddings. Leaving the block charges what was used, or gives it back when nothing was.</summary>
public sealed class EmbeddingHold(UsageHold hold, long expected, decimal weight) : IAsyncDisposable
{
    /// <summary>Charges the tokens the provider counted, or what was expected when it didn't say. Call it with the result in hand.</summary>
    public void Use(long tokens) => hold.Use(Weigh(tokens > 0 ? tokens : expected, weight));

    internal static long Weigh(long tokens, decimal weight) => (long)Math.Ceiling(tokens * weight);

    public ValueTask DisposeAsync() => hold.DisposeAsync();
}
