using System.Text;
using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Assistant;
using Arxtic.Application.Documents.Search;
using Arxtic.Domain.Assistant;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Answers;

/// <summary>A question to the workspace: the run, which documents may answer, the question and earlier turns.</summary>
public sealed record WorkspaceQuestion(Guid RunId, SearchScope Scope, string Question, IReadOnlyList<AssistantTurn> Turns);

/// <summary>The answer (Markdown with links nobody gave made text), its citations checked, the addresses it may link to.</summary>
public sealed record WorkspaceAnswer(
    string Answer, IReadOnlyList<AssistantCitation> Citations, IReadOnlyList<string> AllowedLinks, int Documents, int ModelCalls);

/// <summary>
/// Answers a question from the workspace's documents (CONTRACTS C49): finds passages (<see cref="WorkspaceRetriever"/>),
/// asks the model once for a <c>workspace_answer</c> (C49.3), and checks each citation against the block it names.
/// <list type="bullet">
/// <item><b>Nothing found</b>: the answer says so, with no model call.</item>
/// <item><b>Repairs</b>: a reply that isn't valid JSON, or has no answer, gets a correction and another call, at most
/// <see cref="AssistantLoop.MaxRepairs"/> times and within <c>Assistant:MaxModelCalls</c>.</item>
/// <item><b>Citations</b>: a block key (<c>b3</c>) is verified against that block as shown, or another shown block of its
/// document that holds the quote; a document key (<c>d1</c>) against the document's shown blocks. Unknown keys and quotes
/// not found are kept unverified, like the assistant's (C28.3).</item>
/// </list>
/// The runner meters each call (<see cref="IAssistantModel"/>); the eval calls this with its own corpus and model.
/// </summary>
public sealed class WorkspaceAnswerer(
    WorkspaceRetriever retriever,
    IOptions<AssistantOptions> assistant,
    IOptions<AnswersOptions> answers,
    ILogger<WorkspaceAnswerer> logger)
{
    public const string NothingFound =
        "I couldn't find anything about that in this workspace's documents. Try other words, or search the workspace.";

    public const string NothingFoundInProject =
        "I couldn't find anything about that in this project's documents. Try other words, or ask the whole workspace.";

    public const int MaxCitations = 20;

    /// <summary>Room left in each call's prompt for the instructions, the question and earlier turns, in tokens.</summary>
    private const int PromptOverheadTokens = 3000;

    public async Task<WorkspaceAnswer> AnswerAsync(
        WorkspaceQuestion question, IAssistantModel model, IAssistantObserver observer, CancellationToken cancellationToken)
    {
        await observer.StepAsync("search", $"Searching the workspace for “{Cut(OneLine(question.Question), 120)}”", cancellationToken);
        var earlier = question.Turns.Count > 0 ? question.Turns[^1].Question : null;
        var material = await retriever.RetrieveAsync(question.Scope, question.Question, earlier, PassageChars(), cancellationToken);
        if (material.Documents.Count == 0)
        {
            logger.LogInformation("Ask your workspace {RunId}: nothing found ({Terms} terms, {Matched} matches)",
                question.RunId, material.Terms.Words.Count, material.Matched);
            return new WorkspaceAnswer(question.Scope.ProjectId is null ? NothingFound : NothingFoundInProject, [], [], 0, 0);
        }

        var label = material.Documents.Count == 1
            ? $"Reading “{Cut(material.Documents[0].Document.Title, 120)}”"
            : $"Reading {material.Documents.Count} documents";
        await observer.StepAsync("read_document", label, cancellationToken);
        logger.LogInformation("Ask your workspace {RunId}: {Documents} documents, {Blocks} blocks (of {Matched} matches)",
            question.RunId, material.Documents.Count, material.Documents.Sum(d => d.Blocks.Count), material.Matched);

        var head = WorkspaceAnswerPrompt.Head(question.Question, question.Turns, material);
        var corrections = new StringBuilder();
        var calls = 0;
        var repairs = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (calls >= assistant.Value.MaxModelCalls)
                throw new AssistantFailedException("The model's answers weren't usable. Try again, or ask it differently.");
            var request = new AiRequest(WorkspaceAnswerPrompt.SystemPrompt, head + corrections + WorkspaceAnswerPrompt.Tail,
                WorkspaceAnswerPrompt.SchemaName, WorkspaceAnswerPrompt.Schema, AssistantOptions.MaxOutputTokens);
            calls++;
            ParsedAnswer? parsed;
            string? problem;
            try
            {
                (parsed, problem) = Parse((await model.AskAsync(request, cancellationToken)).Json);
            }
            catch (AiAnswerException ex) when (!ex.Declined)
            {
                (parsed, problem) = (null, "Your last reply wasn't valid JSON for the schema. Reply with exactly one JSON object.");
            }
            if (parsed is not null)
                return Finish(question, material, parsed, calls);
            if (repairs >= AssistantLoop.MaxRepairs)
                throw new AssistantFailedException("The model's answers weren't usable. Try again, or ask it differently.");
            repairs++;
            corrections.Append("<correction>").Append(AssistantPrompt.Escape(problem!)).Append("</correction>\n");
        }
    }

    /// <summary>The passages' share of each prompt, in characters: <c>Answers:PassageTokenBudget</c>, within what three calls may send.</summary>
    private int PassageChars()
    {
        var perCall = assistant.Value.MaxPromptTokens / (1 + AssistantLoop.MaxRepairs) - PromptOverheadTokens;
        return Math.Max(1000, Math.Min(answers.Value.PassageTokenBudget, perCall)) * 4;
    }

    private sealed record ParsedAnswer(string Answer, IReadOnlyList<StepCitation> Citations);

    /// <summary>The reply as an answer, or why it can't be used, in words for the model.</summary>
    private static (ParsedAnswer?, string?) Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            return (null, "Reply with one JSON object: {\"answer\": \"...\", \"citations\": [...]}.");
        var answer = json.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()!.Trim() : "";
        if (answer.Length == 0)
            return (null, "\"answer\" is required: the answer in Markdown, or a sentence saying the documents don't answer it.");
        var citations = new List<StepCitation>();
        if (json.TryGetProperty("citations", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var key = item.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "";
                var quote = item.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString()! : "";
                if (key.Length > 0 && quote.Length > 0)
                    citations.Add(new StepCitation(key, quote));
            }
        }
        return (new ParsedAnswer(answer, citations), null);
    }

    private static WorkspaceAnswer Finish(WorkspaceQuestion question, WorkspaceMaterial material, ParsedAnswer parsed, int calls)
    {
        // Links: only to addresses in the question or in the passages shown (C28.3).
        var read = new AssistantMaterial(Guid.Empty);
        foreach (var document in material.Documents)
        {
            read.DocumentKey(document.Document.Id, document.Document.Title);
            read.AddBlocks(document.Document.Id, document.Blocks.Select(b => new AssistantBlock(b.Block.Id, b.Block.Type, null, b.Block.Markdown, "")));
        }
        var answer = read.UnlinkInvented(Cut(parsed.Answer, AssistantRun.MaxAnswerLength), question.Question);
        var citations = parsed.Citations.Take(MaxCitations * 2).Select(c => Verify(c, material))
            .DistinctBy(c => (c.DocumentId, c.BlockId, c.Quote, c.Verified ? "" : c.Key))
            .Take(MaxCitations).ToList();
        return new WorkspaceAnswer(answer, citations, read.AllowedLinks([answer], question.Question), material.Documents.Count, calls);
    }

    /// <summary>A citation checked against the blocks shown (C49.3).</summary>
    internal static AssistantCitation Verify(StepCitation citation, WorkspaceMaterial material)
    {
        var key = citation.Key.Trim();
        var quote = Cut(citation.Quote, BlockPatchSchema.MaxQuoteLength);
        static bool Holds(RetrievedBlock block, string quote) =>
            AssistantMaterial.Found(block.Block.Markdown, quote) || AssistantMaterial.Found(block.Block.Text, quote);

        RetrievedDocument? document;
        RetrievedBlock? named = null;
        if (material.Block(key) is { } found)
            (document, named) = found;
        else
            document = material.Document(key);
        if (document is null)
            return new AssistantCitation(key, quote, false, null, null, null, null, null);

        var block = named is not null && Holds(named, quote) ? named : document.Blocks.FirstOrDefault(b => Holds(b, quote));
        return new AssistantCitation(key, quote, block is not null, document.Document.Title, null, document.Document.Id,
            (block ?? named)?.Block.Id, null);
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";
}
