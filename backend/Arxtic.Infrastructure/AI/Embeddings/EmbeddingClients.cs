using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents;
using Arxtic.Application.Retrieval;
using Arxtic.Domain.Retrieval;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.AI.Embeddings;

/// <summary>Registered while retrieval is off: every call throws <see cref="FeatureDisabledException"/>.</summary>
public sealed class DisabledEmbeddingClient : IEmbeddingClient
{
    public string Model => string.Empty;

    public int Dimensions => 0;

    public Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, string? title, CancellationToken ct) => throw Off();

    public Task<EmbeddingResult> EmbedQueryAsync(string query, CancellationToken ct) => throw Off();

    private static FeatureDisabledException Off() => new("retrieval");
}

/// <summary>
/// What the providers share: the model and size from <c>Retrieval:*</c>, the input limit, and the reply check (one vector
/// per input, each of <c>Retrieval:Dimensions</c>). Credentials go on each request, never on the shared
/// client, as the AI layer's clients do.
/// </summary>
public abstract class EmbeddingClientBase : IEmbeddingClient
{
    protected EmbeddingClientBase(HttpClient http, IOptions<RetrievalOptions> options, IOptions<AiOptions> ai, ILogger logger)
    {
        Http = http;
        Options = options.Value;
        Ai = ai.Value;
        Logger = logger;
    }

    protected HttpClient Http { get; }
    protected RetrievalOptions Options { get; }
    protected AiOptions Ai { get; }
    protected ILogger Logger { get; }
    protected AiProvider? Provider => Options.ProviderFor(Ai);

    public string Model => Options.Model?.Trim() ?? string.Empty;

    public int Dimensions => Options.Dimensions;

    /// <summary>The size to ask for, or null to leave it out (<c>Retrieval:SendDimensions=false</c>).</summary>
    protected int? RequestedDimensions => Options.SendDimensions ? Dimensions : null;

    /// <summary>Request bodies: a null (a size not asked for) is left out, since some servers refuse the key itself.</summary>
    protected static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, string? title, CancellationToken ct) =>
        EmbedAsync(texts.Select(t => Text(t, title)).ToList(), ct);

    public Task<EmbeddingResult> EmbedQueryAsync(string query, CancellationToken ct) => EmbedAsync([Query(query)], ct);

    /// <summary>A text to be found, as the model takes it.</summary>
    protected virtual string Text(string text, string? title) => string.IsNullOrWhiteSpace(title) ? text : $"{title}\n\n{text}";

    /// <summary>What somebody looks for, as the model takes it.</summary>
    protected virtual string Query(string query) => query;

    private async Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        if (inputs.Count == 0)
            return new EmbeddingResult([], 0);
        if (inputs.Count > IEmbeddingClient.MaxInputs)
            throw new ArgumentException($"At most {IEmbeddingClient.MaxInputs} inputs per call.", nameof(inputs));
        Logger.LogDebug("Embedding {Count} inputs with {Provider} model {Model}", inputs.Count, Provider, Model);
        var (vectors, tokens) = await SendAsync(inputs, ct);
        var counted = tokens ?? inputs.Sum(i => (long)(i.Length + SourceChunker.CharsPerToken - 1) / SourceChunker.CharsPerToken);
        if (vectors.Count != inputs.Count)
            throw new EmbeddingException($"The {Name} embedding model {Model} returned {vectors.Count} embeddings for {inputs.Count} inputs.", counted);
        if (vectors.FirstOrDefault(v => v.Length != Dimensions) is { } wrong)
            throw new EmbeddingException(
                $"The {Name} embedding model {Model} returned {wrong.Length} dimensions, not Retrieval:Dimensions ({Dimensions}). " +
                "Set Retrieval:Dimensions to the model's size, or use a model that takes a size.", counted);
        return new EmbeddingResult(vectors.Select(PackedVector.Pack).ToList(), counted);
    }

    /// <returns>The vectors in input order, and the tokens the provider counted (null when it reports none).</returns>
    protected abstract Task<(IReadOnlyList<float[]> Vectors, long? Tokens)> SendAsync(IReadOnlyList<string> inputs, CancellationToken ct);

    protected async Task<JsonDocument> PostAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"The {Name} embedding model {Model} answered {(int)response.StatusCode}: {TextCut.Prefix(await response.Content.ReadAsStringAsync(ct), 500)}",
                null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    protected static float[] Floats(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            throw new EmbeddingException("The embedding reply has no vector.");
        var values = new float[array.GetArrayLength()];
        var i = 0;
        foreach (var value in array.EnumerateArray())
            values[i++] = value.GetSingle();
        return values;
    }

    private string Name => Provider.ToString()!.ToLowerInvariant();
}

/// <summary>
/// OpenAI-compatible embeddings (<c>POST {BaseUrl}/embeddings</c>), which OpenAI, Ollama and vLLM serve, with
/// <c>dimensions</c> set to <c>Retrieval:Dimensions</c> (unless <c>Retrieval:SendDimensions</c> is off) and the key as a
/// bearer token when there is one.
/// </summary>
public sealed class OpenAiEmbeddingClient(
    HttpClient http, IOptions<RetrievalOptions> options, IOptions<AiOptions> ai, ILogger<OpenAiEmbeddingClient> logger)
    : EmbeddingClientBase(http, options, ai, logger)
{
    public Uri Endpoint => new($"{Options.BaseUrlFor(Ai)!.TrimEnd('/')}/embeddings");

    protected override async Task<(IReadOnlyList<float[]> Vectors, long? Tokens)> SendAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { model = Model, input = inputs, dimensions = RequestedDimensions, encoding_format = "float" },
                options: RequestJson)
        };
        if (Options.ApiKeyFor(Ai) is { } key)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var document = await PostAsync(request, ct);
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new EmbeddingException("The embedding reply has no data.");
        var vectors = data.EnumerateArray()
            .Select((item, position) => (Index: item.TryGetProperty("index", out var index) && index.TryGetInt32(out var i) ? i : position,
                Vector: Floats(item.TryGetProperty("embedding", out var embedding) ? embedding : default)))
            .OrderBy(x => x.Index)
            .Select(x => x.Vector)
            .ToList();
        long? tokens = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "prompt_tokens", "total_tokens" })
            {
                if (usage.TryGetProperty(name, out var count) && count.TryGetInt64(out var value) && value > 0)
                {
                    tokens = value;
                    break;
                }
            }
        }
        return (vectors, tokens);
    }
}

/// <summary>
/// Google's embedding models through <c>{model}:batchEmbedContents</c>: the Gemini API with the key in
/// <c>x-goog-api-key</c>, or Vertex AI in <c>Ai:ProjectId</c> and <c>Ai:Location</c> with an Application Default
/// Credentials token. What a text is for goes in front of it, the way <c>gemini-embedding-2</c> takes it.
/// </summary>
public sealed class GoogleEmbeddingClient(
    HttpClient http, IOptions<RetrievalOptions> options, IOptions<AiOptions> ai, IGoogleAccess google,
    ILogger<GoogleEmbeddingClient> logger) : EmbeddingClientBase(http, options, ai, logger)
{
    private const string GeminiApi = "https://generativelanguage.googleapis.com/v1beta";

    private bool IsVertex => Provider == AiProvider.Vertex;

    public Uri Endpoint
    {
        get
        {
            var models = IsVertex
                ? AiConnection.GoogleModels(Ai)
                : $"{(Options.BaseUrlFor(Ai) ?? GeminiApi).TrimEnd('/')}/models";
            return new Uri($"{models}/{Uri.EscapeDataString(Model)}:batchEmbedContents");
        }
    }

    protected override string Text(string text, string? title) =>
        $"title: {(string.IsNullOrWhiteSpace(title) ? "none" : title)} | text: {text}";

    protected override string Query(string query) => $"task: search result | query: {query}";

    protected override async Task<(IReadOnlyList<float[]> Vectors, long? Tokens)> SendAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new
            {
                requests = inputs.Select(text => new
                {
                    // Vertex AI refuses it: the model is in the address.
                    model = IsVertex ? null : $"models/{Model}",
                    content = new { parts = new[] { new { text } } },
                    outputDimensionality = RequestedDimensions
                })
            }, options: RequestJson)
        };
        if (IsVertex)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await google.GetTokenAsync(ct));
        else
            request.Headers.Add("x-goog-api-key", Options.ApiKeyFor(Ai));

        using var document = await PostAsync(request, ct);
        var root = document.RootElement;
        if (!root.TryGetProperty("embeddings", out var embeddings) || embeddings.ValueKind != JsonValueKind.Array)
            throw new EmbeddingException("The embedding reply has no embeddings.");
        long? counted = root.TryGetProperty("usageMetadata", out var usage) && usage.TryGetProperty("promptTokenCount", out var count)
            ? count.GetInt64()
            : null;
        return (embeddings.EnumerateArray().Select(e => Floats(e.TryGetProperty("values", out var values) ? values : default)).ToList(), counted);
    }
}
