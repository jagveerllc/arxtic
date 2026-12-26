using System.Net;
using System.Text.Json;
using Arxtic.Application.Retrieval;
using Arxtic.Domain.Retrieval;
using Arxtic.Infrastructure.AI;
using Arxtic.Infrastructure.AI.Embeddings;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Retrieval;

/// <summary>The providers' embedding requests and replies (C43.3), against a fake handler: never a real provider.</summary>
public class EmbeddingClientTests
{
    private static string Vector(int dims, float value) => "[" + string.Join(',', Enumerable.Repeat(value.ToString(System.Globalization.CultureInfo.InvariantCulture), dims)) + "]";

    [Fact]
    public async Task OpenAi_PostsEmbeddings_WithTheSizeAndBearerKey_AndOrdersByIndex()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, $$$"""
            {"object":"list","data":[
              {"object":"embedding","index":1,"embedding":[0,0.5,0,0]},
              {"object":"embedding","index":0,"embedding":[0.25,0,0,0]}],
             "model":"text-embedding-3-small","usage":{"prompt_tokens":7,"total_tokens":7}}
            """);
        var client = new OpenAiEmbeddingClient(new HttpClient(handler),
            Options.Create(new RetrievalOptions { Enabled = true, Model = "text-embedding-3-small", Dimensions = 4, ApiKey = "sk-embed" }),
            Options.Create(new AiOptions { Provider = AiProvider.OpenAI, BaseUrl = "https://api.openai.com/v1/", ApiKey = "sk-chat" }),
            NullLogger<OpenAiEmbeddingClient>.Instance);

        var result = await client.EmbedAsync(["first", "second"], "Handbook", default);

        PackedVector.Similarity(result.Vectors[0], PackedVector.Pack([1, 0, 0, 0])).Should().BeApproximately(1, 0.001);
        PackedVector.Similarity(result.Vectors[1], PackedVector.Pack([0, 1, 0, 0])).Should().BeApproximately(1, 0.001);
        result.Tokens.Should().Be(7);
        var request = handler.Requests.Single();
        request.RequestUri.Should().Be(new Uri("https://api.openai.com/v1/embeddings"));
        request.Headers.Authorization!.ToString().Should().Be("Bearer sk-embed");
        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        body.RootElement.GetProperty("model").GetString().Should().Be("text-embedding-3-small");
        body.RootElement.GetProperty("dimensions").GetInt32().Should().Be(4);
        body.RootElement.GetProperty("encoding_format").GetString().Should().Be("float");
        body.RootElement.GetProperty("input").EnumerateArray().Select(i => i.GetString()).Should().Equal("Handbook\n\nfirst", "Handbook\n\nsecond");
    }

    [Fact]
    public async Task WithSendDimensionsOff_NoProviderIsSentASize_AndRepliesAreStillCheckedAgainstIt()
    {
        var openAi = FakeHttpMessageHandler.Json(HttpStatusCode.OK, $$$"""{"data":[{"index":0,"embedding":{{{Vector(3, 1)}}}}]}""");
        var google = FakeHttpMessageHandler.Json(HttpStatusCode.OK, $$$"""{"embeddings":[{"values":{{{Vector(3, 1)}}}}]}""");
        var options = Options.Create(new RetrievalOptions
        {
            Enabled = true, Model = "text-embedding-ada-002", Dimensions = 3, SendDimensions = false, BaseUrl = "http://embed:8000/v1", ApiKey = "k"
        });
        var ai = Options.Create(new AiOptions { Provider = AiProvider.Vertex, ProjectId = "proj", Location = "global" });

        await new OpenAiEmbeddingClient(new HttpClient(openAi), options, ai, NullLogger<OpenAiEmbeddingClient>.Instance)
            .EmbedQueryAsync("x", default);
        await new GoogleEmbeddingClient(new HttpClient(google), options, ai, new StaticToken(), NullLogger<GoogleEmbeddingClient>.Instance)
            .EmbedQueryAsync("x", default);

        using (var body = JsonDocument.Parse(openAi.RequestBodies.Single()))
        {
            body.RootElement.TryGetProperty("dimensions", out _).Should().BeFalse("the key itself is refused by such models");
            body.RootElement.GetProperty("encoding_format").GetString().Should().Be("float");
        }
        using (var body = JsonDocument.Parse(google.RequestBodies.Single()))
            body.RootElement.GetProperty("requests")[0].TryGetProperty("outputDimensionality", out _).Should().BeFalse();

        var wrongSize = new OpenAiEmbeddingClient(
            new HttpClient(FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":[{"index":0,"embedding":[1,0]}]}""")),
            options, ai, NullLogger<OpenAiEmbeddingClient>.Instance);
        var act = () => wrongSize.EmbedAsync(["x"], null, default);
        (await act.Should().ThrowAsync<EmbeddingException>()).Which.Message.Should().Contain("2 dimensions");
    }

    [Fact]
    public async Task OpenAi_OnAnOllamaInstall_InheritsTheAiAddress_WithoutAKey()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, $$$"""{"data":[{"index":0,"embedding":{{{Vector(3, 1)}}}}]}""");
        var client = new OpenAiEmbeddingClient(new HttpClient(handler),
            Options.Create(new RetrievalOptions { Enabled = true, Model = "nomic-embed-text", Dimensions = 3 }),
            Options.Create(new AiOptions { Provider = AiProvider.OpenAI, BaseUrl = "http://host.docker.internal:11434/v1" }),
            NullLogger<OpenAiEmbeddingClient>.Instance);

        var result = await client.EmbedQueryAsync("four words go here", default);

        handler.Requests.Single().RequestUri.Should().Be(new Uri("http://host.docker.internal:11434/v1/embeddings"));
        handler.Requests.Single().Headers.Authorization.Should().BeNull();
        result.Tokens.Should().Be(5, "without usage, four characters a token");
    }

    [Theory]
    [InlineData("""{"data":[{"index":0,"embedding":[1,0]}]}""", "2 dimensions")]
    [InlineData("""{"data":[]}""", "0 embeddings for 1 inputs")]
    [InlineData("""{"error":"none"}""", "no data")]
    public async Task OpenAi_AnUnusableReply_IsAnEmbeddingException(string reply, string expected)
    {
        var client = new OpenAiEmbeddingClient(new HttpClient(FakeHttpMessageHandler.Json(HttpStatusCode.OK, reply)),
            Options.Create(new RetrievalOptions { Enabled = true, Provider = AiProvider.OpenAI, Model = "m", Dimensions = 3, BaseUrl = "http://embed:8000/v1" }),
            Options.Create(new AiOptions { Provider = AiProvider.Anthropic }), NullLogger<OpenAiEmbeddingClient>.Instance);

        var act = () => client.EmbedAsync(["x"], null, default);

        (await act.Should().ThrowAsync<EmbeddingException>()).Which.Message.Should().Contain(expected);
    }

    [Fact]
    public async Task OpenAi_AnError_IsAnHttpRequestException_WithTheProvidersMessage()
    {
        var client = new OpenAiEmbeddingClient(
            new HttpClient(FakeHttpMessageHandler.Json(HttpStatusCode.BadRequest, """{"error":{"message":"This model does not support dimensions"}}""")),
            Options.Create(new RetrievalOptions { Enabled = true, Provider = AiProvider.OpenAI, Model = "m", Dimensions = 3, BaseUrl = "http://embed:8000/v1" }),
            Options.Create(new AiOptions()), NullLogger<OpenAiEmbeddingClient>.Instance);

        var act = () => client.EmbedAsync(["x"], null, default);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("does not support dimensions");
    }

    private static GoogleEmbeddingClient Google(FakeHttpMessageHandler handler, AiOptions ai) => new(new HttpClient(handler),
        Options.Create(new RetrievalOptions { Enabled = true, Model = "gemini-embedding-2", Dimensions = 2 }), Options.Create(ai), new StaticToken(),
        NullLogger<GoogleEmbeddingClient>.Instance);

    [Fact]
    public async Task GeminiApi_BatchEmbedsContents_SayingWhatEachTextIsFor()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            $$$"""{"embeddings":[{"values":{{{Vector(2, 0.1f)}}}},{"values":{{{Vector(2, 0.2f)}}}}],"usageMetadata":{"promptTokenCount":9}}""");

        var result = await Google(handler, new AiOptions { Provider = AiProvider.Gemini, ApiKey = "g-key" }).EmbedAsync(["abcd", "efgh"], "Handbook", default);

        result.Vectors.Should().HaveCount(2);
        result.Tokens.Should().Be(9);
        var request = handler.Requests.Single();
        request.RequestUri.Should().Be(new Uri("https://generativelanguage.googleapis.com/v1beta/models/gemini-embedding-2:batchEmbedContents"));
        request.Headers.GetValues("x-goog-api-key").Should().Equal("g-key");
        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        var first = body.RootElement.GetProperty("requests")[0];
        first.GetProperty("model").GetString().Should().Be("models/gemini-embedding-2");
        first.GetProperty("outputDimensionality").GetInt32().Should().Be(2);
        first.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString().Should().Be("title: Handbook | text: abcd");
    }

    [Fact]
    public async Task VertexAi_TakesTheSameCall_WithATokenAndNoModelInIt()
    {
        var handler = FakeHttpMessageHandler.Json(HttpStatusCode.OK, $$$"""{"embeddings":[{"values":{{{Vector(2, 0.3f)}}}}]}""");

        var result = await Google(handler, new AiOptions { Provider = AiProvider.Vertex, ProjectId = "proj", Location = "global" })
            .EmbedQueryAsync("cost of a seat", default);

        result.Tokens.Should().Be(11, "estimated: the reply has no count");
        handler.Requests.Single().RequestUri.Should().Be(new Uri(
            "https://aiplatform.googleapis.com/v1/projects/proj/locations/global/publishers/google/models/gemini-embedding-2:batchEmbedContents"));
        handler.Requests.Single().Headers.Authorization!.ToString().Should().Be("Bearer adc-token");
        using var body = JsonDocument.Parse(handler.RequestBodies.Single());
        var only = body.RootElement.GetProperty("requests")[0];
        only.TryGetProperty("model", out _).Should().BeFalse("Vertex AI refuses it there");
        only.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString().Should().Be("task: search result | query: cost of a seat");
    }

    [Fact]
    public async Task Disabled_ThrowsAiDisabled_AndTooManyInputsAreRefused()
    {
        var act = () => new DisabledEmbeddingClient().EmbedAsync(["x"], null, default);
        await act.Should().ThrowAsync<FeatureDisabledException>();

        var client = new OpenAiEmbeddingClient(new HttpClient(FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}")),
            Options.Create(new RetrievalOptions { Enabled = true, Model = "m", BaseUrl = "http://embed:8000/v1" }), Options.Create(new AiOptions()),
            NullLogger<OpenAiEmbeddingClient>.Instance);
        var tooMany = () => client.EmbedAsync(Enumerable.Repeat("x", IEmbeddingClient.MaxInputs + 1).ToList(), null, default);
        await tooMany.Should().ThrowAsync<ArgumentException>();
        (await client.EmbedAsync([], null, default)).Vectors.Should().BeEmpty();
    }

    private sealed class StaticToken : IGoogleAccess
    {
        public Task<string> GetTokenAsync(CancellationToken ct) => Task.FromResult("adc-token");
    }
}
