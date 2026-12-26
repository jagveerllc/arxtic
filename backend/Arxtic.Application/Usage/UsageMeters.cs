using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Usage;

/// <summary>
/// Arxtic's meters. Names are product-local; the control plane prices them as <c>arxtic.&lt;meter&gt;</c>.
/// docs/workspaces.md documents each one.
/// </summary>
public static class UsageMeters
{
    /// <summary>
    /// AI tokens per AI generation, weighed by the model (<see cref="AiModel.Weigh"/>). Held with an estimate before the
    /// model is called, charged with what the provider reported afterwards.
    /// </summary>
    public const string AiTokens = "ai_tokens";

    /// <summary>
    /// Holds AI tokens of the workspace's usage for one piece of work. Give the answer's tokens to
    /// <see cref="UsageHold.Use"/> once there is an answer: without one the hold is given back, so a failed call is free.
    /// </summary>
    public static Task<UsageHold> ReserveTokensAsync(
        this IUsageMeter usage, Workspace workspace, string sub, long tokens, string operation, CancellationToken cancellationToken) =>
        usage.ReserveAsync(workspace.ExternalId, sub, AiTokens, tokens, operation, cancellationToken);
}

/// <summary>How many tokens text takes, before a model counted them.</summary>
public static class AiTokenEstimate
{
    /// <summary>The most a live section's run is held for writing.</summary>
    public const int MaxOutputTokens = 8_192;

    /// <summary>What a live section with a few sources typically reads, for the check before one is queued.</summary>
    public const int TypicalPrompt = 8_000;

    /// <summary>Roughly four characters per token.</summary>
    public static long Of(long characters) => (characters + 3) / 4;
}
