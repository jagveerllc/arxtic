using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Usage;
using Arxtic.Infrastructure.AI;
using Arxtic.Tests.Assistant;
using Arxtic.Tests.LiveSections;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Xunit;
using static Arxtic.Tests.Assistant.AssistantApiHarness;

namespace Arxtic.Tests.Ai;

/// <summary>
/// Choosing a model (CONTRACTS C51): what <c>/api/config</c> lists, and
/// that the assistant, Ask your workspace and live sections send the chosen model and count its tokens at its multiplier.
/// </summary>
public sealed class ModelChoiceTests
{
    /// <summary>The hosted shape: a default, and two dearer models at 2 and 3 times.</summary>
    private static Dictionary<string, string?> Offered() => new()
    {
        ["Ai:Models:0:Id"] = "test-model",
        ["Ai:Models:0:Name"] = "Test Helium",
        ["Ai:Models:1:Id"] = "neon-model",
        ["Ai:Models:1:UsageMultiplier"] = "2",
        ["Ai:Models:2:Id"] = "carbon-model",
        ["Ai:Models:2:Name"] = "Test Carbon",
        ["Ai:Models:2:UsageMultiplier"] = "3"
    };

    [Fact]
    public async Task Config_ListsTheModels_TheDefaultFirst_AndNoneWhileAiIsOff()
    {
        await using var on = new AssistantApiHarness(Offered());
        var config = await on.As(on.Member).GetFromJsonAsync<JsonElement>("/api/config");
        var models = config.GetProperty("settings").GetProperty("ai").GetProperty("models").EnumerateArray()
            .Select(m => (m.GetProperty("id").GetString(), m.GetProperty("name").GetString(), m.GetProperty("usageMultiplier").GetDecimal(),
                m.GetProperty("default").GetBoolean()))
            .ToList();
        models.Should().Equal(
            ("test-model", "Test Helium", 1m, true),
            ("neon-model", "Neon Model", 2m, false),
            ("carbon-model", "Test Carbon", 3m, false));

        await using var off = new AssistantApiHarness(ai: false);
        var none = await off.As(off.Member).GetFromJsonAsync<JsonElement>("/api/config");
        none.GetProperty("settings").GetProperty("ai").GetProperty("models").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task TheAssistant_AsksTheChosenModel_RecordsIt_AndMetersItsTokensThreeTimes()
    {
        await using var h = new AssistantApiHarness(Offered());
        var first = await h.DocumentAsync();
        var second = await h.DocumentAsync();
        h.Ai.Then(new { kind = "answer", answer = "Starter is $12.", citations = Array.Empty<object>() });

        var byDefault = await h.RunAsync(h.Member, first, new { prompt = "What does Starter cost?" });
        var byCarbon = await h.RunAsync(h.Member, second, new { prompt = "What does Starter cost?", model = "carbon-model" });

        byDefault.GetProperty("model").GetString().Should().Be("test-model");
        byCarbon.GetProperty("model").GetString().Should().Be("carbon-model");
        h.Ai.Requests.Select(r => r.Model!.Id).Should().Equal("test-model", "carbon-model");
        h.Runs.Runs.Select(r => r.ModelName).Should().BeEquivalentTo(["test-model", "carbon-model"]);

        var reserved = h.Usage.Reserved.Select(r => r.Quantity).ToList();
        reserved[1].Should().Be(reserved[0] * 3, "the same prompt reserves three times as many tokens on a model counted 3x");
        h.Usage.Committed.Select(c => c.Quantity).Should().Equal(1200m, 3600m);
        h.Runs.Runs.Should().OnlyContain(r => r.PromptTokens == 1000 && r.OutputTokens == 200, "the run keeps the provider's own counts");
    }

    [Fact]
    public async Task TheAssistant_MetersOutputAtItsOwnWeight_WhenTheModelSetsOne()
    {
        // Priced like Google prices Gemini Helium: output tokens cost five times input tokens.
        await using var h = new AssistantApiHarness(new Dictionary<string, string?>
        {
            ["Ai:Models:0:Id"] = "test-model",
            ["Ai:Models:0:OutputMultiplier"] = "5",
            ["Ai:Models:0:CachedInputMultiplier"] = "0.05"
        });
        var document = await h.DocumentAsync();
        h.Ai.Then(new { kind = "answer", answer = "Starter is $12.", citations = Array.Empty<object>() });

        await h.RunAsync(h.Member, document, new { prompt = "What does Starter cost?" });

        h.Usage.Committed.Select(c => c.Quantity).Should().Equal(1000m + 5 * 200m);
        var promptTokens = (h.Ai.Requests.Single().Instruction.Length + h.Ai.Requests.Single().Prompt.Length + 3) / 4;
        h.Usage.Reserved.Single().Quantity.Should().Be(promptTokens + 5L * Arxtic.Application.Assistant.AssistantOptions.MaxOutputTokens);
        h.Runs.Runs.Single().PromptTokens.Should().Be(1000, "the run keeps the provider's own counts");
    }

    [Fact]
    public async Task AModelTheServerDoesntOffer_Is400_AndNothingRuns()
    {
        await using var h = new AssistantApiHarness(Offered());
        var document = await h.DocumentAsync();

        var response = await h.AskAsync(h.Member, document, new { prompt = "What does Starter cost?", model = "gpt-9" });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Choose one of the offered AI models.");
        var draft = await h.As(h.Member).PostAsJsonAsync(h.Live.Url("assistant"), new { prompt = "A brief", projectId = h.Live.Roadmap.Id, model = "gpt-9" });
        draft.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var ask = await h.As(h.Member).PostAsJsonAsync(h.Live.Url("ask"), new { question = "What does Starter cost?", model = "gpt-9" });
        ask.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        h.Runs.Runs.Should().BeEmpty();
        h.Usage.Reserved.Should().BeEmpty();
    }

    [Fact]
    public async Task AskYourWorkspace_AnswersWithTheChosenModel()
    {
        await using var h = new AssistantApiHarness(Offered());
        var document = await h.DocumentAsync("# Pricing\nStarter is $12 per seat");
        h.Tools.Search.Results.Add(new Arxtic.Application.Documents.Search.SearchMatch(document, h.Live.Roadmap.Id, "Pricing", "", DateTime.UtcNow));
        h.Ai.Then(new { answer = "Starter is $12 per seat.", citations = new object[] { new { key = "b2", quote = "Starter is $12 per seat" } } });

        var response = await h.As(h.Member).PostAsJsonAsync(h.Live.Url("ask"), new { question = "What does Starter cost per seat?", model = "neon-model" });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var run = await h.WaitAsync(h.Member, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetGuid());

        run.GetProperty("status").GetString().Should().Be("Succeeded", run.ToString());
        run.GetProperty("model").GetString().Should().Be("neon-model");
        h.Ai.Requests.Single().Model!.Id.Should().Be("neon-model");
        h.Usage.Committed.Single().Quantity.Should().Be(2400m);
    }

    [Fact]
    public async Task ALiveSection_KeepsItsModel_UntilEmptiedBackToTheDefault_AndRefusesOneNotOffered()
    {
        await using var h = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi(Offered()));
        var doc = await h.CreateDocumentAsync();

        var created = await h.CreateSectionAsync(doc, new { instruction = "Prices", model = "neon-model" });
        created.GetProperty("model").GetString().Should().Be("neon-model");
        var id = created.GetProperty("id").GetGuid();

        var renamed = await h.As(h.Member).PutAsJsonAsync(h.Url($"sections/{id}"), new { title = "Plans" });
        (await renamed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("model").GetString().Should().Be("neon-model", "a field left out stays");

        var refused = await h.As(h.Member).PutAsJsonAsync(h.Url($"sections/{id}"), new { model = "gpt-9" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var refusedCreate = await h.As(h.Member).PostAsJsonAsync(h.Url($"documents/{doc}/sections"), new { instruction = "Prices", model = "gpt-9" });
        refusedCreate.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var reset = await h.As(h.Member).PutAsJsonAsync(h.Url($"sections/{id}"), new { model = "" });
        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        (await reset.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("model").ValueKind.Should().Be(JsonValueKind.Null);
        h.Store.Sections.Single(s => s.Id == id).AiModel.Should().BeNull();
    }

    [Fact]
    public async Task UpdateNow_AsksForUsageAtTheSectionsMultiplier()
    {
        await using var metered = new LiveSectionsApiHarness(LiveSectionsApiHarness.WithAi(Offered()));
        var doc = await metered.CreateDocumentAsync();
        var source = metered.AddSource();
        var section = await metered.CreateSectionAsync(doc, new
        {
            instruction = "Prices", model = "carbon-model", inputs = new[] { new { kind = "Source", sourceId = source.Id } }
        });
        metered.Jobs.Jobs.Clear();

        var run = await metered.As(metered.Member).PostAsync(metered.Url($"sections/{section.GetProperty("id").GetGuid()}/run"), null);

        run.StatusCode.Should().Be(HttpStatusCode.Accepted, await run.Content.ReadAsStringAsync());
        metered.Factory.Usage.Reserved.Single().Quantity.Should().Be((AiTokenEstimate.TypicalPrompt + AiTokenEstimate.MaxOutputTokens) * 3);
    }
}
