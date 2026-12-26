using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Retrieval;

/// <summary>
/// The <c>Retrieval</c> configuration section (CONTRACTS C43.1, docs/configuration.md#retrieval). Off by default. On,
/// long sources are chunked and embedded, and a section run or the assistant reads the passages most relevant to what
/// it's doing instead of model-picked excerpts. Documents are embedded too, and found by what they mean.
/// </summary>
public sealed class RetrievalOptions
{
    public const string SectionName = "Retrieval";

    public bool Enabled { get; set; }

    /// <summary>
    /// <c>gemini</c>, <c>vertex</c> or <c>openai</c>. Unset means <c>Ai:Provider</c> when that's one of them; Anthropic
    /// has no embeddings API, so an <c>anthropic</c> install sets it.
    /// </summary>
    public AiProvider? Provider { get; set; }

    /// <summary>An embedding model the provider serves, for example <c>text-embedding-3-small</c> or <c>nomic-embed-text</c>.</summary>
    public string? Model { get; set; }

    /// <summary>The embedding size asked for where the provider takes one; a reply of another size fails the embedding.</summary>
    public int Dimensions { get; set; } = 768;

    /// <summary>
    /// Whether <see cref="Dimensions"/> is sent to the provider (OpenAI's <c>dimensions</c>, Google's
    /// <c>outputDimensionality</c>). Off for a model that refuses the parameter (OpenAI's <c>text-embedding-ada-002</c>,
    /// some vLLM servers): <see cref="Dimensions"/> must then be the model's own size, which every reply is still checked
    /// against.
    /// </summary>
    public bool SendDimensions { get; set; } = true;

    /// <summary>
    /// <c>openai</c>: the base URL that serves <c>/embeddings</c>. <c>gemini</c>: the Gemini API base (optional). Unset
    /// uses <c>Ai:BaseUrl</c>, but only when <see cref="Provider"/> is <c>Ai:Provider</c>'s.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Secret. Unset uses <c>Ai:ApiKey</c>, but only when <see cref="Provider"/> is <c>Ai:Provider</c>'s.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The size of a chunk, in tokens (about four characters each).</summary>
    public int ChunkTokens { get; set; } = 400;

    /// <summary>The most chunks a search returns.</summary>
    public int TopK { get; set; } = 12;

    /// <summary>A snapshot whose text is shorter than this, in tokens, isn't embedded.</summary>
    public int MinSourceTokens { get; set; } = 4000;

    /// <summary>A snapshot that makes more chunks than this isn't embedded (it's partial), and runs use excerpts for it.</summary>
    public int MaxChunksPerSnapshot { get; set; } = 2000;

    /// <summary>
    /// How alike a document's passage and a search have to be to count as related (cosine). Models differ: 0.65 suits
    /// <c>gemini-embedding-2</c>.
    /// </summary>
    public double MinSimilarity { get; set; } = 0.65;

    /// <summary>How many <c>ai_tokens</c> of the workspace's usage a token counts as, like <c>Ai:Models</c>' weights.</summary>
    public decimal UsageMultiplier { get; set; } = 1;

    /// <summary>The provider embeddings go to: <see cref="Provider"/>, else <c>Ai:Provider</c> when it serves embeddings.</summary>
    public AiProvider? ProviderFor(AiOptions ai) =>
        Provider ?? (ai.Provider is AiProvider.Gemini or AiProvider.Vertex or AiProvider.OpenAI ? ai.Provider : null);

    /// <summary>
    /// The base URL embeddings go to. <c>Ai:BaseUrl</c> is only inherited by the same provider, so a key or address meant
    /// for one provider is never sent to another.
    /// </summary>
    public string? BaseUrlFor(AiOptions ai) => Blank(BaseUrl) ?? (Inherits(ai) ? Blank(ai.BaseUrl) : null);

    /// <summary>The API key embeddings send, inherited from <c>Ai:ApiKey</c> as <see cref="BaseUrlFor"/> is.</summary>
    public string? ApiKeyFor(AiOptions ai) => Blank(ApiKey) ?? (Inherits(ai) ? Blank(ai.ApiKey) : null);

    /// <summary>Retrieval is on and has what it needs (startup validation refuses it on otherwise).</summary>
    public bool IsActive(AiOptions ai) => Enabled && ai.Enabled && ProviderFor(ai) is not null && !string.IsNullOrWhiteSpace(Model);

    private bool Inherits(AiOptions ai) => ProviderFor(ai) is { } provider && provider == ai.Provider;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Fails startup on an out-of-range value, and when retrieval is on without a usable provider and model (CLAUDE.md's
/// rule for an integration chosen explicitly). Off, only the ranges are checked.
/// </summary>
public sealed class RetrievalOptionsValidator(IOptions<AiOptions> aiOptions) : IValidateOptions<RetrievalOptions>
{
    public const int MinDimensions = 8;
    public const int MaxDimensions = 16_000;
    public const int MinChunkTokens = 50;
    public const int MaxChunkTokens = 2000;
    public const int MaxTopK = 100;
    public const int MaxMinSourceTokens = 1_000_000;
    public const int MaxChunksLimit = 10_000;
    public const int MaxModelLength = 200;
    public const int MaxUsageMultiplier = 1000;

    public ValidateOptionsResult Validate(string? name, RetrievalOptions options)
    {
        var errors = new List<string>();
        if (options.Dimensions is < MinDimensions or > MaxDimensions)
            errors.Add($"Retrieval:Dimensions must be {MinDimensions} to {MaxDimensions}, not {options.Dimensions}.");
        if (options.ChunkTokens is < MinChunkTokens or > MaxChunkTokens)
            errors.Add($"Retrieval:ChunkTokens must be {MinChunkTokens} to {MaxChunkTokens}, not {options.ChunkTokens}.");
        if (options.TopK is < 1 or > MaxTopK)
            errors.Add($"Retrieval:TopK must be 1 to {MaxTopK}, not {options.TopK}.");
        if (options.MinSourceTokens is < 0 or > MaxMinSourceTokens)
            errors.Add($"Retrieval:MinSourceTokens must be 0 to {MaxMinSourceTokens}, not {options.MinSourceTokens}.");
        if (options.MaxChunksPerSnapshot is < 1 or > MaxChunksLimit)
            errors.Add($"Retrieval:MaxChunksPerSnapshot must be 1 to {MaxChunksLimit}, not {options.MaxChunksPerSnapshot}.");
        if (options.MinSimilarity is not (> 0 and <= 1))
            errors.Add($"Retrieval:MinSimilarity must be more than 0 and at most 1, not {options.MinSimilarity}.");
        if (options.UsageMultiplier is not (> 0 and <= MaxUsageMultiplier))
            errors.Add($"Retrieval:UsageMultiplier must be more than 0 and at most {MaxUsageMultiplier}, not {options.UsageMultiplier}.");
        if (options.Model is { Length: > MaxModelLength })
            errors.Add($"Retrieval:Model must be at most {MaxModelLength} characters.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !IsHttpUrl(options.BaseUrl))
            errors.Add("Retrieval:BaseUrl must be an absolute http(s) URL when it is set.");
        if (options.Provider is AiProvider.None or AiProvider.Anthropic)
            errors.Add("Retrieval:Provider must be gemini, vertex or openai: Anthropic has no embeddings API.");
        if (options.Enabled)
            errors.AddRange(EnabledErrors(options, aiOptions.Value));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static IEnumerable<string> EnabledErrors(RetrievalOptions options, AiOptions ai)
    {
        if (!ai.Enabled)
        {
            yield return "Retrieval:Enabled needs AI on (Ai:Provider): section runs and the assistant are what read retrieved passages.";
            yield break;
        }
        if (string.IsNullOrWhiteSpace(options.Model))
            yield return "Retrieval:Model is required when Retrieval:Enabled is true: an embedding model the provider serves " +
                         "(for example text-embedding-3-small, or nomic-embed-text on Ollama).";
        switch (options.ProviderFor(ai))
        {
            case null:
                yield return $"Retrieval:Provider is required when Ai:Provider is '{ai.Provider.ToString().ToLowerInvariant()}': " +
                             "Anthropic has no embeddings API. Set it to gemini, vertex or openai.";
                break;
            case AiProvider.OpenAI when !IsHttpUrl(options.BaseUrlFor(ai)):
                yield return "Retrieval:BaseUrl must be an absolute URL for the openai provider (it is Ai:BaseUrl when Ai:Provider is openai too).";
                break;
            case AiProvider.Gemini when options.ApiKeyFor(ai) is null:
                yield return "Retrieval:ApiKey is required for the gemini provider (it is Ai:ApiKey when Ai:Provider is gemini too).";
                break;
            case AiProvider.Vertex when string.IsNullOrWhiteSpace(ai.ProjectId) || string.IsNullOrWhiteSpace(ai.Location):
                yield return "Ai:ProjectId and Ai:Location are required for the vertex retrieval provider.";
                break;
        }
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
