using System.Text.Json;
using Arxtic.Application.Answers;
using Arxtic.Application.Assistant;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.Retrieval;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Answers;

/// <summary>Ask your workspace's terms, retrieval (C49.2) and answerer (C49.3), without the API.</summary>
public sealed class WorkspaceAnswersTests
{
    private static readonly Guid Workspace = Guid.NewGuid();
    private readonly AnswerCorpusFake _corpus = new();

    private WorkspaceRetriever Retriever(AnswersOptions? options = null) => new(_corpus, Options.Create(options ?? new AnswersOptions()));

    // ---- Terms ----

    [Fact]
    public void Terms_DropStopWordsAndPunctuation_InOrder_FirstOccurrenceOnly()
    {
        var terms = QuestionTerms.From("What's the refund policy for annual plans? Refund, please!");
        terms.Words.Should().Equal("refund", "policy", "annual", "plans");
        terms.Stems.Should().Equal("refund", "policy", "annual", "plan");
    }

    [Theory]
    [InlineData("policies", "polic")]
    [InlineData("approved", "approv")]
    [InlineData("approves", "approve")]
    [InlineData("expenses", "expens")]
    [InlineData("indexes", "index")]
    [InlineData("deploys", "deploy")]
    [InlineData("status", "status")]
    [InlineData("analysis", "analysis")]
    [InlineData("v2.4", "v2.4")]
    [InlineData("runs", "runs")]
    public void Stem_CutsPluralAndVerbEndings_KeepingFourLetters(string word, string stem) => QuestionTerms.Stem(word).Should().Be(stem);

    [Fact]
    public void Terms_AddTheEarlierQuestionsWords_AfterTheQuestions_UpToEight()
    {
        var terms = QuestionTerms.From("and the price?", "What does the Northwind contract cost per seat and month in Europe and Asia?");
        terms.Words.Should().HaveCount(QuestionTerms.MaxTerms);
        terms.Words[0].Should().Be("price");
        terms.Words.Should().Contain("northwind");
    }

    [Fact]
    public void Terms_OfOnlyStopWords_AreEmpty() => QuestionTerms.From("What is it, and how?").IsEmpty.Should().BeTrue();

    [Fact]
    public void Mentions_IsAWordPrefix() =>
        (QuestionTerms.Mentions("we approved it", "approv"), QuestionTerms.Mentions("disapproved", "approv")).Should().Be((true, false));

    // ---- Retrieval ----

    [Fact]
    public async Task Retrieval_FindsDocumentsMatchingOnlySomeWords_ThroughTheirStems_RarestWordFirst()
    {
        var handbook = _corpus.Add("Finance handbook", ["# Finance handbook", "## Expense reports", "Expense reports are approved by Priya Shah.", "## Invoices", "Invoices are paid in 30 days."]);
        _corpus.Add("Travel", ["# Travel", "Book flights two weeks ahead; expenses go through the report tool."]);

        var material = await Retriever().RetrieveAsync(new SearchScope(Workspace, null, []), "Who approves expenses?", null, null, default);

        material.Documents[0].Document.Id.Should().Be(handbook.Id, "it mentions both words");
        material.Documents.Should().HaveCount(2);
        var blocks = material.Documents[0].Blocks.Select(b => b.Block.Markdown).ToList();
        blocks.Should().Contain("Expense reports are approved by Priya Shah.");
        blocks.Should().Contain("## Expense reports", "a block's heading comes with it");
        material.Documents[0].Blocks.Select(b => b.Key).Should().OnlyHaveUniqueItems();
        _corpus.Searches[0].Words.Should().Equal("approves", "expenses");
        _corpus.Searches.Skip(1).Select(s => s.Words.Single()).Should().Equal("approve", "expens");
    }

    [Fact]
    public async Task Retrieval_ReadsOneProjectOnly_WhenAsked()
    {
        _corpus.Add("Support SLA", ["First response within 4 business hours."]);
        _corpus.Add("Partner SLA", ["First response within 1 business day."], AnswerCorpusFake.OtherProject);

        var material = await Retriever().RetrieveAsync(new SearchScope(Workspace, AnswerCorpusFake.Project, []), "first response time", null, null, default);

        material.Documents.Select(d => d.Document.Title).Should().Equal("Support SLA");
        _corpus.Searches.Should().OnlyContain(s => s.ProjectId == AnswerCorpusFake.Project);
    }

    [Fact]
    public async Task Retrieval_LeavesOutTrashedDocuments_AndFindsNothingForStopWords()
    {
        _corpus.Add("Refunds", ["Refunds within 30 days."], trashed: true);

        (await Retriever().RetrieveAsync(new SearchScope(Workspace, null, []), "refunds", null, null, default)).Documents.Should().BeEmpty();
        (await Retriever().RetrieveAsync(new SearchScope(Workspace, null, []), "what is it?", null, null, default)).Documents.Should().BeEmpty();
        _corpus.Searches.Should().HaveCount(1, "a question of stop words searches nothing");
    }

    [Fact]
    public async Task Retrieval_KeepsWithinTheBudget_BestBlocksFirst_AtMostMaxDocuments()
    {
        for (var i = 0; i < 12; i++)
            _corpus.Add($"Notes {i}", Enumerable.Range(0, 40).Select(n => $"Paragraph {n} about the quarterly roadmap and nothing else of note here.").ToList());
        var target = _corpus.Add("Roadmap", ["# Roadmap", "The quarterly roadmap ships search in March.", new string('x', 3000) + " roadmap"]);

        var material = await Retriever(new AnswersOptions { MaxDocuments = 4 }).RetrieveAsync(new SearchScope(Workspace, null, []), "quarterly roadmap search", null, 4000, default);

        material.Documents.Should().HaveCount(4);
        material.Documents[0].Document.Id.Should().Be(target.Id, "its title and text match every word");
        material.Documents[0].Blocks.Select(b => b.Block.Markdown).Should().Contain("The quarterly roadmap ships search in March.");
        var shown = material.Documents.Sum(d => d.Blocks.Sum(b => b.Block.Markdown.Length + 60));
        shown.Should().BeLessThanOrEqualTo(4000 + 2, "a cut block's \" …\" isn't counted");
        material.Documents.SelectMany(d => d.Blocks).Should().OnlyContain(b => b.Block.Markdown.Length <= WorkspaceRetriever.MaxBlockChars + 2);
    }

    [Fact]
    public async Task Retrieval_OfATitleOnlyMatch_ReadsTheDocumentsFirstBlocks()
    {
        _corpus.Add("Holiday calendar 2027", ["- 1 January: New Year's Day", "- 3 April: Good Friday"]);

        var material = await Retriever().RetrieveAsync(new SearchScope(Workspace, null, []), "holiday calendar", null, null, default);

        material.Documents.Single().Blocks.Select(b => b.Block.Markdown).Should().Equal("- 1 January: New Year's Day", "- 3 April: Good Friday");
    }

    [Fact]
    public async Task Retrieval_AlsoReadsWhatSaysItInOtherWords_FromTheCloseBlockOn()
    {
        _corpus.Add("Leave policy", ["Everyone gets 25 days off a year.", new string('x', 2000)]);
        var contract = _corpus.Add("Contract", [new string('y', 2000), "## Ending it", "Either side may end the agreement with a month's notice.", new string('z', 2000)]);
        _corpus.Related.Add((contract, 2, 0.8));

        var material = await Retriever().RetrieveAsync(new SearchScope(Workspace, null, []), "How do we leave the deal?", null, null, default);

        material.Documents.Select(d => d.Document.Title).Should().BeEquivalentTo("Leave policy", "Contract");
        material.Documents.Single(d => d.Document == contract).Blocks.Select(b => b.Index).Should().Equal(
            [1, 2, 3], "the close block, its heading and what follows, not the document's beginning");
    }

    // ---- The answerer ----

    private sealed class Model(ScriptedAiClient client) : IAssistantModel
    {
        public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken) => client.AskAsync(request, cancellationToken);
    }

    private sealed class Steps : IAssistantObserver
    {
        public List<(string Tool, string Label)> Seen { get; } = [];

        public Task StepAsync(string tool, string label, CancellationToken cancellationToken)
        {
            Seen.Add((tool, label));
            return Task.CompletedTask;
        }
    }

    private WorkspaceAnswerer Answerer() =>
        new(Retriever(), Options.Create(new AssistantOptions()), Options.Create(new AnswersOptions()), NullLogger<WorkspaceAnswerer>.Instance);

    private static WorkspaceQuestion Question(string text, Guid? project = null, IReadOnlyList<AssistantTurn>? turns = null) =>
        new(Guid.NewGuid(), new SearchScope(Workspace, project, []), text, turns ?? []);

    [Fact]
    public async Task Answer_VerifiesCitationsAgainstTheBlocksShown_AndRelocatesAMiskeyedQuote()
    {
        _corpus.Add("Refund policy", ["# Refund policy", "Customers can request a refund within 30 days.", "Refunds take five business days."]);
        var ai = new ScriptedAiClient().Then(request => new
        {
            answer = "Within 30 days ([policy](https://evil.example)).",
            citations = new object[]
            {
                new { key = "b2", quote = "request a refund within 30 days" },
                new { key = "b1", quote = "Refunds take five business days" },
                new { key = "d1", quote = "Customers can request a refund" },
                new { key = "b2", quote = "made up words here" },
                new { key = "b9", quote = "no such block at all" }
            }
        });
        var steps = new Steps();

        var answer = await Answerer().AnswerAsync(Question("How long do customers have for a refund?"), new Model(ai), steps, default);

        answer.Answer.Should().Be("Within 30 days (policy).", "a link nobody gave is text");
        answer.AllowedLinks.Should().BeEmpty();
        answer.Citations.Select(c => (c.Key, c.Verified, c.Label)).Should().Equal(
            ("b2", true, "Refund policy"), ("b1", true, "Refund policy"), ("d1", true, "Refund policy"), ("b2", false, "Refund policy"), ("b9", false, null));
        answer.Citations[1].BlockId.Should().EndWith("-2", "the quote is in the block after the one it named");
        answer.Citations[2].BlockId.Should().EndWith("-1");
        answer.Citations.Take(3).Should().OnlyContain(c => c.DocumentId != null);
        steps.Seen.Select(s => s.Tool).Should().Equal("search", "read_document");
        steps.Seen[1].Label.Should().Be("Reading “Refund policy”");
        var prompt = ai.Requests.Single();
        prompt.Name.Should().Be(WorkspaceAnswerPrompt.SchemaName);
        prompt.Prompt.Should().StartWith("<request mode=\"workspace\">");
        prompt.Prompt.Should().Contain("<document key=\"d1\" title=\"Refund policy\" project=\"Handbook\" edited=\"2026-11-01\">");
        prompt.Prompt.Should().Contain("<block key=\"b2\" type=\"paragraph\"><![CDATA[Customers can request a refund within 30 days.]]></block>");
    }

    [Fact]
    public async Task Answer_WhenNothingMatches_SaysSo_WithoutAModelCall()
    {
        _corpus.Add("Release notes", ["Version 2.4 adds dark mode."]);
        var ai = new ScriptedAiClient();

        var answer = await Answerer().AnswerAsync(Question("Lisbon office lease?"), new Model(ai), new Steps(), default);
        var scoped = await Answerer().AnswerAsync(Question("Lisbon office lease?", AnswerCorpusFake.Project), new Model(ai), new Steps(), default);

        (answer.Answer, scoped.Answer).Should().Be((WorkspaceAnswerer.NothingFound, WorkspaceAnswerer.NothingFoundInProject));
        answer.Citations.Should().BeEmpty();
        ai.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Answer_RepairsAReplyWithoutAnAnswer_ThenGivesUp()
    {
        _corpus.Add("Refund policy", ["Refunds within 30 days."]);
        var ai = new ScriptedAiClient().Then(new { answer = "", citations = Array.Empty<object>() }).Then(new { answer = "Within 30 days.", citations = Array.Empty<object>() });

        var answer = await Answerer().AnswerAsync(Question("refunds"), new Model(ai), new Steps(), default);

        answer.Answer.Should().Be("Within 30 days.");
        ai.Requests[1].Prompt.Should().Contain("<correction>\"answer\" is required");
        var never = new ScriptedAiClient().Then(new { citations = Array.Empty<object>() });
        var failing = () => Answerer().AnswerAsync(Question("refunds"), new Model(never), new Steps(), default);
        await failing.Should().ThrowAsync<AssistantFailedException>();
        never.Requests.Should().HaveCount(1 + AssistantLoop.MaxRepairs);
    }

    [Fact]
    public async Task Answer_PutsEarlierTurnsInThePrompt_AndSearchesTheirWords()
    {
        _corpus.Add("Northwind contract", ["The Northwind contract renews on 1 March 2027.", "It costs $40,000 a year."]);
        var ai = new ScriptedAiClient().Then(new { answer = "$40,000 a year.", citations = Array.Empty<object>() });

        await Answerer().AnswerAsync(Question("and what does it cost?", turns: [new AssistantTurn("When does the Northwind contract renew?", "1 March 2027.")]),
            new Model(ai), new Steps(), default);

        ai.Requests.Single().Prompt.Should().Contain("<turn><question><![CDATA[When does the Northwind contract renew?]]></question>");
        _corpus.Searches[0].Words.Should().Contain("northwind");
    }

    [Fact]
    public void Schema_IsAFlatObjectWithAnswerAndCitations()
    {
        var schema = WorkspaceAnswerPrompt.Schema;
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("answer", "citations");
        schema.GetProperty("additionalProperties").ValueKind.Should().Be(JsonValueKind.False);
    }
}
