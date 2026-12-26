using Arxtic.Application.Retrieval;
using Arxtic.Infrastructure.AI;
using Arxtic.Infrastructure.AI.Embeddings;
using Arxtic.Infrastructure.Retrieval;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Retrieval;

public class RetrievalOptionsTests
{
    [Fact]
    public void Off_ByDefault_WithADisabledClient_AndNoProviderNeeded()
    {
        using var services = Build(new());

        var options = services.GetRequiredService<IOptions<RetrievalOptions>>().Value;
        options.Enabled.Should().BeFalse();
        options.Dimensions.Should().Be(768);
        (options.ChunkTokens, options.TopK, options.MinSourceTokens, options.MaxChunksPerSnapshot, options.MinSimilarity)
            .Should().Be((400, 12, 4000, 2000, 0.65));
        services.GetRequiredService<IEmbeddingClient>().Should().BeOfType<DisabledEmbeddingClient>();
    }

    [Theory]
    [InlineData("openai", null, typeof(OpenAiEmbeddingClient))]
    [InlineData("gemini", null, typeof(GoogleEmbeddingClient))]
    [InlineData("vertex", null, typeof(GoogleEmbeddingClient))]
    [InlineData("anthropic", "openai", typeof(OpenAiEmbeddingClient))]
    [InlineData("anthropic", "gemini", typeof(GoogleEmbeddingClient))]
    public void On_SelectsTheProvidersClient(string ai, string? retrieval, Type expected)
    {
        using var services = Build(new()
        {
            ["Ai:Provider"] = ai, ["Ai:ApiKey"] = "k", ["Ai:ProjectId"] = "a-project", ["Ai:BaseUrl"] = "http://localhost:11434/v1",
            ["Ai:Model"] = ai switch { "anthropic" => "claude-sonnet-5-5", "openai" => "llama", _ => null },
            ["Retrieval:Enabled"] = "true", ["Retrieval:Provider"] = retrieval, ["Retrieval:Model"] = "embed",
            ["Retrieval:BaseUrl"] = retrieval == "openai" ? "http://localhost:11434/v1" : null, ["Retrieval:ApiKey"] = retrieval is null ? null : "r"
        });

        services.GetRequiredService<IOptions<RetrievalOptions>>().Value.Enabled.Should().BeTrue();
        services.GetRequiredService<IEmbeddingClient>().Should().BeOfType(expected);
    }

    [Theory]
    [InlineData("none", null, null, "Ai:Provider")]
    [InlineData("anthropic", null, null, "Retrieval:Provider is required")]
    [InlineData("anthropic", "anthropic", null, "Anthropic has no embeddings")]
    [InlineData("anthropic", "openai", null, "Retrieval:BaseUrl")]
    [InlineData("anthropic", "gemini", null, "Retrieval:ApiKey")]
    [InlineData("openai", null, "", "Retrieval:Model")]
    public void On_WithoutAUsableProviderOrModel_FailsValidation(string ai, string? provider, string? model, string expected)
    {
        using var services = Build(new()
        {
            ["Ai:Provider"] = ai, ["Ai:ApiKey"] = "anthropic-key", ["Ai:BaseUrl"] = "http://localhost:11434/v1",
            ["Ai:Model"] = ai switch { "anthropic" => "claude-sonnet-5-5", "openai" => "llama", _ => null },
            ["Retrieval:Enabled"] = "true", ["Retrieval:Provider"] = provider, ["Retrieval:Model"] = model ?? "embed"
        });

        var act = () => services.GetRequiredService<IOptions<RetrievalOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(expected);
    }

    [Theory]
    [InlineData("Retrieval:Dimensions", "4")]
    [InlineData("Retrieval:ChunkTokens", "10")]
    [InlineData("Retrieval:TopK", "0")]
    [InlineData("Retrieval:MinSourceTokens", "-1")]
    [InlineData("Retrieval:MaxChunksPerSnapshot", "20000")]
    [InlineData("Retrieval:MinSimilarity", "0")]
    [InlineData("Retrieval:MinSimilarity", "1.1")]
    [InlineData("Retrieval:BaseUrl", "not a url")]
    public void OutOfRange_FailsValidation_EvenOff(string key, string value)
    {
        using var services = Build(new() { [key] = value });

        var act = () => services.GetRequiredService<IOptions<RetrievalOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(key);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public void ComposesEmptyValues_BindAsUnset(string enabled)
    {
        using var services = Build(new()
        {
            ["Ai:Provider"] = "openai", ["Ai:Model"] = "llama", ["Ai:BaseUrl"] = "http://host.docker.internal:11434/v1",
            ["Retrieval:Enabled"] = enabled, ["Retrieval:Provider"] = "", ["Retrieval:Model"] = enabled == "true" ? "nomic-embed-text" : "",
            ["Retrieval:Dimensions"] = "768", ["Retrieval:BaseUrl"] = "", ["Retrieval:ApiKey"] = ""
        });

        var options = services.GetRequiredService<IOptions<RetrievalOptions>>().Value;

        options.Provider.Should().BeNull();
        options.BaseUrlFor(services.GetRequiredService<IOptions<AiOptions>>().Value).Should().Be("http://host.docker.internal:11434/v1");
        services.GetRequiredService<IEmbeddingClient>().Should().BeOfType(enabled == "true" ? typeof(OpenAiEmbeddingClient) : typeof(DisabledEmbeddingClient));
    }

    [Fact]
    public void AnotherProvider_NeverInheritsTheAiKeyOrAddress()
    {
        var ai = new AiOptions { Provider = AiProvider.Anthropic, ApiKey = "anthropic-key", BaseUrl = "https://api.anthropic.com/v1" };

        var openai = new RetrievalOptions { Provider = AiProvider.OpenAI };
        openai.ApiKeyFor(ai).Should().BeNull();
        openai.BaseUrlFor(ai).Should().BeNull();

        var same = new RetrievalOptions();
        var openAiInstall = new AiOptions { Provider = AiProvider.OpenAI, ApiKey = "sk", BaseUrl = "http://ollama:11434/v1" };
        same.ApiKeyFor(openAiInstall).Should().Be("sk");
        same.BaseUrlFor(openAiInstall).Should().Be("http://ollama:11434/v1");
        new RetrievalOptions { BaseUrl = "http://embed:8000/v1" }.BaseUrlFor(openAiInstall).Should().Be("http://embed:8000/v1");
    }

    [Fact]
    public void EmbeddingClients_BoundTimeAndResponseSize()
    {
        using var services = Build(new()
        {
            ["Ai:Provider"] = "openai", ["Ai:BaseUrl"] = "http://localhost:11434/v1",
            ["Retrieval:Enabled"] = "true", ["Retrieval:Model"] = "nomic-embed-text"
        });

        var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IEmbeddingClient));

        http.Timeout.Should().Be(TimeSpan.FromMinutes(2));
        http.MaxResponseContentBufferSize.Should().Be(32 * 1024 * 1024);
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        // A key set to null would bind as null: leave unset ones out.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.Where(s => s.Value is not null)).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddArxticAi(configuration);
        services.AddRetrieval(configuration);
        return services.BuildServiceProvider();
    }
}
