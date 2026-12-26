using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Tools;
using Arxtic.Domain.Assistant;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Assistant;

/// <summary>The loop's limits (C28.2), from <see cref="AssistantOptions"/>.</summary>
public sealed record AssistantLimits(int MaxSteps, int MaxModelCalls, int MaxPromptTokens, int SourceTokenBudget)
{
    public static AssistantLimits From(AssistantOptions options) =>
        new(options.MaxSteps, options.MaxModelCalls, options.MaxPromptTokens, options.SourceTokenBudget);
}

/// <summary>An edit the model proposed, with the hash of the block as it read it, and its citations by source ID.</summary>
public sealed record AssistantEdit(PatchOp Op, string Block, string? Markdown, string? BaseHash, IReadOnlyList<PatchCitation> Citations);

/// <summary>
/// What a request produced: an answer (for a draft, the whole new document) with its verified citations; edits with a
/// summary (for a draft, the summary is the title); proposed live sections; and what it took. <see cref="AllowedLinks"/>
/// are the addresses the answer and summary may link to (C28.3), the only links the web app keeps.
/// </summary>
public sealed record AssistantResult(
    string? Answer,
    IReadOnlyList<AssistantCitation> Citations,
    string? Summary,
    IReadOnlyList<AssistantEdit> Edits,
    IReadOnlyList<AssistantSectionProposal> Proposals,
    IReadOnlyList<string> ToolsCalled,
    int Steps,
    int ModelCalls,
    long PromptTokens,
    long OutputTokens,
    IReadOnlyList<string>? AllowedLinks = null);

/// <summary>The request couldn't finish; <see cref="Exception.Message"/> is for the person.</summary>
public sealed class AssistantFailedException(string message) : Exception(message);

/// <summary>
/// The assistant's JSON step loop (CONTRACTS C28.2, decision 13): every reply is one <c>assistant_step</c> from
/// <see cref="IAiClient.AskAsync"/>, so it works on every provider. A tool step runs one of the read-only tools
/// (<see cref="IAssistantReader"/>, as the person) and its result joins the prompt; a final step ends it.
/// <list type="bullet">
/// <item><b>Limits.</b> At most <c>MaxSteps</c> tool steps, then one final step without tools; at most
/// <c>MaxModelCalls</c> model calls, repairs included; at most <c>MaxPromptTokens</c> prompt tokens over all calls: each
/// result is cut so that the next call and a final one still fit, and when nothing more fits the next call is the final one.</item>
/// <item><b>Repairs.</b> A step that isn't valid or can't be used (an unknown key, a tool after the last step, edits in the
/// wrong mode) gets a correction and another call, at most <see cref="MaxRepairs"/> times. A tool step taken
/// before isn't run again: the model is pointed at its result.</item>
/// <item><b>Output is data.</b> Edits come back for <c>EditProposer</c> (always a suggestion); proposals are only
/// proposals; an answer's citations are verified against what this request read, and its links to addresses nobody
/// gave are turned into text.</item>
/// </list>
/// The runner meters each call (<see cref="IAssistantModel"/>) and the eval runs the same loop on its fixtures.
/// </summary>
public sealed class AssistantLoop(IAssistantReader reader, IAssistantModel model, IAssistantObserver observer, AssistantLimits limits)
{
    public const int MaxRepairs = 2;
    public const int MaxCitations = 20;
    public const int MaxProposals = 5;
    public const int MaxProposalSources = 5;
    public const int MaxProposalTitle = 200;
    public const int MaxProposalInstruction = 2000;
    public const int MaxSearchHits = 10;
    public const int MaxListedSources = 50;
    public const int MaxQuery = 200;
    private const int MaxShownStep = 500;

    /// <summary>The draft's body may be as long as one reply.</summary>
    public const int MaxDraftLength = 60_000;

    /// <summary>A result smaller than this many tokens isn't worth a step: the next call is the final one instead.</summary>
    private const int MinResultTokens = 250;

    private const int CharsPerToken = 4;

    public async Task<AssistantResult> RunAsync(AssistantContext context, CancellationToken cancellationToken)
    {
        var material = new AssistantMaterial(context.Document.Id);
        material.AddBlocks(context.Document.Id, context.Selection);
        var head = AssistantPrompt.Head(context, source =>
        {
            var key = material.SourceKey(source.Id, source.Name, source.Url);
            material.AddSourceText(source.Id, source.Text);
            return key;
        });
        var steps = new StringBuilder();
        var toolsCalled = new List<string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        int toolSteps = 0, calls = 0, repairs = 0;
        long promptTokens = 0, outputTokens = 0;
        var final = limits.MaxSteps == 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (calls >= limits.MaxModelCalls)
                throw new AssistantFailedException("The assistant couldn't finish within the model calls one request may make. Try a narrower request.");
            var user = Prompt(head, steps, limits.MaxSteps - toolSteps, final);
            var estimate = Tokens(AssistantPrompt.SystemPrompt.Length + user.Length);
            // Room for this call and a final one after it, or this is the final one.
            if (!final && promptTokens + 2 * estimate > limits.MaxPromptTokens)
            {
                final = true;
                user = Prompt(head, steps, 0, final);
            }
            if (promptTokens + estimate > limits.MaxPromptTokens)
                throw new AssistantFailedException("This request needs more reading than one assistant request allows. Try a narrower request.");

            var request = new AiRequest(AssistantPrompt.SystemPrompt, user, AssistantStepSchema.Name, AssistantStepSchema.Schema,
                AssistantOptions.MaxOutputTokens);
            calls++;
            AiAnswer completion;
            try
            {
                completion = await model.AskAsync(request, cancellationToken);
            }
            catch (AiAnswerException ex) when (!ex.Declined)
            {
                promptTokens += ex.Usage?.Input ?? estimate;
                outputTokens += ex.Usage?.Output ?? 0;
                if (repairs >= MaxRepairs)
                    throw new AssistantFailedException("The model's answers weren't valid steps.");
                repairs++;
                Correct(steps, "Your last reply wasn't valid JSON for the step schema. Reply with exactly one JSON step.");
                continue;
            }
            promptTokens += completion.Usage?.Input ?? estimate;
            outputTokens += completion.Usage?.Output ?? 0;

            AssistantStep step;
            string? problem;
            try
            {
                step = AssistantStep.FromJson(completion.Json);
                problem = Check(step, context.Mode, final, material);
            }
            catch (FormatException ex)
            {
                step = null!;
                problem = ex.Message;
            }
            if (problem is not null)
            {
                if (repairs >= MaxRepairs)
                    throw new AssistantFailedException("The model's answers weren't usable steps.");
                repairs++;
                Correct(steps, problem);
                continue;
            }

            if (step.Kind != AssistantStep.ToolKind)
                return Finish(step, context, material, toolsCalled, toolSteps, calls, promptTokens, outputTokens);

            // A result must leave room for the next call and a final one.
            var resultTokens = (int)Math.Min(limits.SourceTokenBudget, (limits.MaxPromptTokens - promptTokens) / 2 - estimate - 500);
            if (resultTokens < MinResultTokens)
            {
                final = true;
                steps.Append("<note>There's no room to read more in this request.</note>\n");
                continue;
            }
            toolSteps++;
            if (toolSteps >= limits.MaxSteps)
                final = true;
            var shown = Shown(step);
            if (!taken.Add(shown))
            {
                steps.Append("<note>You already took the step ").Append(AssistantPrompt.Escape(shown)).Append(": its result is above.</note>\n");
                continue;
            }
            toolsCalled.Add(step.Tool!);
            await observer.StepAsync(step.Tool!, Label(step, context, material), cancellationToken);
            steps.Append("<step>").Append(AssistantPrompt.CData(shown)).Append("</step>\n")
                .Append(await RunToolAsync(step, context, material, resultTokens * CharsPerToken, cancellationToken));
        }
    }

    private static string Prompt(string head, StringBuilder steps, int stepsLeft, bool final) =>
        head + (steps.Length > 0 ? "<steps>\n" + steps + "</steps>\n" : "") + AssistantPrompt.Tail(stepsLeft, final);

    private static long Tokens(int characters) => (characters + CharsPerToken - 1) / CharsPerToken;

    private static void Correct(StringBuilder steps, string problem) =>
        steps.Append("<correction>").Append(AssistantPrompt.Escape(problem)).Append("</correction>\n");

    /// <summary>A tool step as the next prompts show it: its tool and the arguments it gave.</summary>
    private static string Shown(AssistantStep step)
    {
        var args = step.Args;
        return Cut(JsonSerializer.Serialize(
            new { step.Tool, Args = new StepArgs(Blank(args.DocumentId), Blank(args.SectionId), Blank(args.SourceId), Blank(args.Query), Blank(args.Cursor)) },
            StepJson), MaxShownStep);
    }

    private static readonly JsonSerializerOptions StepJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Why the step can't be used, in words for the model; null when it can.</summary>
    internal static string? Check(AssistantStep step, AssistantMode mode, bool final, AssistantMaterial material)
    {
        switch (step.Kind)
        {
            case AssistantStep.ToolKind:
                if (final)
                    return "There are no more tool steps. Reply with your final step.";
                switch (step.Tool)
                {
                    case "read_document":
                        return material.TryDocument(step.Args.DocumentId, out _)
                            ? null
                            : "read_document: documentId is a key from search (d1, d2...); leave it out for this document.";
                    case "read_section":
                        return Guid.TryParse(step.Args.SectionId, out _) ? null : "read_section: sectionId is a live section's id from <document>.";
                    case "list_sources":
                        return null;
                    case "read_source":
                        return material.TrySource(step.Args.SourceId, out _)
                            ? null
                            : "read_source: sourceId is a key from list_sources or a <source> (s1, s2...).";
                    case "search":
                        return string.IsNullOrWhiteSpace(step.Args.Query) ? "search: give a query." : null;
                    default:
                        return $"There is no tool \"{step.Tool}\". The tools are {string.Join(", ", AssistantStepSchema.Tools)}.";
                }
            case AssistantStep.AnswerKind:
                return string.IsNullOrWhiteSpace(step.Answer) ? "An answer step needs \"answer\"." : null;
            case AssistantStep.EditsKind:
                if (mode == AssistantMode.SuggestSections)
                    return "This request proposes live sections: end with a sections step.";
                if (step.Edits.Count == 0)
                    return "An edits step needs at least one edit.";
                return step.Edits.Count > BlockPatchSchema.MaxEdits ? $"At most {BlockPatchSchema.MaxEdits} edits." : null;
            case AssistantStep.SectionsKind:
                if (mode is AssistantMode.Ask or AssistantMode.Refine or AssistantMode.Check)
                    return mode == AssistantMode.Refine ? "This request rewrites the selection: end with an edits step." : "End with an answer step.";
                return step.Sections.Count == 0 ? "A sections step needs at least one section." : null;
            default:
                return "\"kind\" is tool, answer, edits or sections.";
        }
    }

    private static string Label(AssistantStep step, AssistantContext context, AssistantMaterial material)
    {
        switch (step.Tool)
        {
            case "read_document":
                material.TryDocument(step.Args.DocumentId, out var documentId);
                return documentId == context.Document.Id
                    ? "Reading the document"
                    : $"Reading “{Cut(material.DocumentOf(documentId)?.Title ?? "a document", 120)}”";
            case "read_section":
                var section = Guid.TryParse(step.Args.SectionId, out var sectionId) ? context.Document.Sections.FirstOrDefault(s => s.Id == sectionId) : null;
                return section is null ? "Reading a live section" : $"Reading the live section “{Cut(section.Title, 120)}”";
            case "list_sources":
                return "Listing the sources";
            case "read_source":
                material.TrySource(step.Args.SourceId, out var sourceId);
                return $"Reading “{Cut(material.SourceName(sourceId) ?? "a source", 120)}”";
            case "search":
                return $"Searching for “{Cut(step.Args.Query ?? "", 120)}”";
            default:
                return step.Tool ?? "";
        }
    }

    /// <summary>Runs a tool step and gives its result as markup; a refusal is the result too.</summary>
    private async Task<string> RunToolAsync(
        AssistantStep step, AssistantContext context, AssistantMaterial material, int maxChars, CancellationToken cancellationToken)
    {
        var tool = step.Tool!;
        var result = new StringBuilder();
        try
        {
            switch (tool)
            {
                case "read_document":
                {
                    material.TryDocument(step.Args.DocumentId, out var documentId);
                    var page = await reader.ReadDocumentAsync(documentId, Blank(step.Args.Cursor), cancellationToken);
                    var (blocks, next) = Fit(page.Blocks, page.NextCursor, maxChars);
                    material.AddBlocks(documentId, blocks);
                    var name = documentId == context.Document.Id ? "current" : material.DocumentOf(documentId)?.Key ?? "";
                    result.Append("<tool_result name=\"read_document\" document=\"").Append(AssistantPrompt.Attribute(name))
                        .Append("\" title=\"").Append(AssistantPrompt.Attribute(page.Title)).Append("\">\n");
                    foreach (var block in blocks)
                        AssistantPrompt.AppendBlock(result, block);
                    if (next is not null)
                        result.Append("<more cursor=\"").Append(AssistantPrompt.Attribute(next)).Append("\"/>\n");
                    break;
                }
                case "read_section":
                {
                    var section = await reader.ReadSectionAsync(context.Document.Id, Guid.Parse(step.Args.SectionId!), cancellationToken);
                    var (blocks, _) = Fit(section.Blocks, null, maxChars / 2);
                    material.AddBlocks(context.Document.Id, blocks);
                    result.Append("<tool_result name=\"read_section\" id=\"").Append(section.Id).Append("\" title=\"")
                        .Append(AssistantPrompt.Attribute(section.Title)).Append("\" mode=\"").Append(AssistantPrompt.Attribute(section.Mode))
                        .Append("\" state=\"").Append(AssistantPrompt.Attribute(section.State)).Append("\">\n");
                    result.Append("<instruction>").Append(AssistantPrompt.CData(Cut(section.Instruction, 4000))).Append("</instruction>\n");
                    foreach (var input in section.Inputs.Take(20))
                        result.Append("<input>").Append(AssistantPrompt.CData(Cut(input, 1000))).Append("</input>\n");
                    foreach (var run in section.RecentRuns.Take(5))
                        result.Append("<run>").Append(AssistantPrompt.CData(Cut(run, 1000))).Append("</run>\n");
                    foreach (var block in blocks)
                        AssistantPrompt.AppendBlock(result, block);
                    break;
                }
                case "list_sources":
                {
                    var sources = await reader.ListSourcesAsync(context.Document.Id, cancellationToken);
                    result.Append("<tool_result name=\"list_sources\">\n");
                    foreach (var source in sources.Take(MaxListedSources))
                    {
                        var key = material.SourceKey(source.Id, source.Name, source.Url);
                        result.Append("<source key=\"").Append(key).Append("\" name=\"").Append(AssistantPrompt.Attribute(source.Name))
                            .Append("\" connector=\"").Append(AssistantPrompt.Attribute(source.Connector)).Append('"');
                        if (!string.IsNullOrWhiteSpace(source.Url))
                            result.Append(" url=\"").Append(AssistantPrompt.Attribute(source.Url)).Append('"');
                        result.Append("/>\n");
                    }
                    break;
                }
                case "read_source":
                {
                    material.TrySource(step.Args.SourceId, out var sourceId);
                    // Retrieval (C43.4): what to look for is the step's query, else the person's question.
                    var part = await reader.ReadSourceAsync(context.Document.Id, sourceId, Blank(step.Args.Cursor), Math.Max(1000, maxChars),
                        Blank(step.Args.Query) ?? context.Prompt, cancellationToken);
                    var key = material.SourceKey(part.Id, part.Name, part.Url);
                    material.AddSourceText(part.Id, part.Text);
                    result.Append("<tool_result name=\"read_source\">\n");
                    AssistantPrompt.AppendSource(result, key, part);
                    break;
                }
                case "search":
                {
                    var hits = await reader.SearchAsync(Cut(step.Args.Query!.Trim(), MaxQuery), MaxSearchHits, cancellationToken);
                    result.Append("<tool_result name=\"search\">\n");
                    var size = 0;
                    foreach (var hit in hits.Where(h => h.DocumentId != context.Document.Id))
                    {
                        size += hit.Snippet.Length + hit.Title.Length + 60;
                        if (size > maxChars)
                            break;
                        var key = material.DocumentKey(hit.DocumentId, hit.Title);
                        material.AddDocumentText(hit.DocumentId, hit.Snippet);
                        result.Append("<hit key=\"").Append(key).Append("\" title=\"").Append(AssistantPrompt.Attribute(hit.Title)).Append("\">")
                            .Append(AssistantPrompt.CData(hit.Snippet)).Append("</hit>\n");
                    }
                    break;
                }
            }
        }
        catch (ToolException refusal)
        {
            result.Clear();
            result.Append("<tool_result name=\"").Append(AssistantPrompt.Attribute(tool)).Append("\" error=\"").Append(AssistantPrompt.Attribute(refusal.Code))
                .Append("\">").Append(AssistantPrompt.Escape(Cut(refusal.Message, 300))).Append('\n');
        }
        return result.Append("</tool_result>\n").ToString();
    }

    /// <summary>The blocks that fit <paramref name="maxChars"/> (at least one, cut), and where to continue.</summary>
    private static (IReadOnlyList<AssistantBlock> Blocks, string? Next) Fit(IReadOnlyList<AssistantBlock> blocks, string? next, int maxChars)
    {
        var kept = new List<AssistantBlock>();
        var size = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var cost = block.Markdown.Length + block.Id.Length + 60;
            if (size + cost > maxChars)
            {
                if (kept.Count == 0)
                    kept.Add(block with { Markdown = Cut(block.Markdown, Math.Max(200, maxChars - 200)) });
                return (kept, kept.Count < blocks.Count ? blocks[kept.Count].Id : next);
            }
            kept.Add(block);
            size += cost;
        }
        return (kept, next);
    }

    private AssistantResult Finish(
        AssistantStep step, AssistantContext context, AssistantMaterial material, IReadOnlyList<string> toolsCalled, int steps, int calls,
        long promptTokens, long outputTokens)
    {
        var mode = context.Mode;
        string? answer = null;
        if (!string.IsNullOrWhiteSpace(step.Answer))
        {
            answer = mode == AssistantMode.Draft
                ? Cut(step.Answer.Trim(), MaxDraftLength)
                : material.UnlinkInvented(Cut(step.Answer.Trim(), AssistantRun.MaxAnswerLength), context.Prompt);
        }
        // A draft written as edits: their Markdown is the document.
        if (mode == AssistantMode.Draft && answer is null && step.Edits.Count > 0)
            answer = Cut(string.Join("\n\n", step.Edits.Where(e => !string.IsNullOrWhiteSpace(e.Markdown)).Select(e => e.Markdown!.Trim())), MaxDraftLength);
        if (mode == AssistantMode.Draft && string.IsNullOrWhiteSpace(answer))
            throw new AssistantFailedException("The assistant didn't write the document.");

        var citations = step.Citations.Take(MaxCitations).Select(material.Verify).ToList();
        var edits = mode is AssistantMode.Ask or AssistantMode.Refine or AssistantMode.Check
            ? step.Edits.Take(BlockPatchSchema.MaxEdits)
                .Select(e => new AssistantEdit(e.Op, e.Block, e.Markdown, material.Block(e.Block)?.Hash, material.EditCitations(e.Citations)))
                .ToList()
            : [];
        var summary = string.IsNullOrWhiteSpace(step.Summary) ? null : Cut(step.Summary.Trim(), BlockPatchSchema.MaxSummaryLength);
        // The summary is shown as the answer when there is none (C28.3): its links follow the same rule.
        if (summary is not null && mode != AssistantMode.Draft)
            summary = Cut(material.UnlinkInvented(summary, context.Prompt), BlockPatchSchema.MaxSummaryLength);
        var allowedLinks = mode == AssistantMode.Draft ? [] : material.AllowedLinks([answer, summary], context.Prompt);
        var proposals = mode is AssistantMode.SuggestSections or AssistantMode.Draft ? Proposals(step, mode, material) : [];
        return new AssistantResult(answer, citations, summary, edits, proposals, toolsCalled, steps, calls, promptTokens, outputTokens, allowedLinks);
    }

    /// <summary>
    /// The proposed live sections: a known mode (else Keep current), blocks of the document read in this request and
    /// outside live sections (a draft's have none yet), sources by key or as an http(s) address.
    /// </summary>
    private static List<AssistantSectionProposal> Proposals(AssistantStep step, AssistantMode mode, AssistantMaterial material)
    {
        var proposals = new List<AssistantSectionProposal>();
        foreach (var section in step.Sections)
        {
            if (string.IsNullOrWhiteSpace(section.Title))
                continue;
            var sectionMode = section.Mode is "KeepCurrent" or "AddItems" or "Watch" ? section.Mode : "KeepCurrent";
            var blocks = mode == AssistantMode.Draft
                ? []
                : section.Blocks.Distinct(StringComparer.Ordinal).Where(b => material.Block(b) is { SectionId: null }).Take(AssistantOptions.MaxSelectionBlocks).ToList();
            var sources = new List<AssistantProposalSource>();
            foreach (var source in section.Sources)
            {
                if (material.SourceIdOf(source.Key) is { } id)
                    sources.Add(new AssistantProposalSource(id, null));
                else if (IsWebAddress(source.Url))
                    sources.Add(new AssistantProposalSource(null, source.Url!.Trim()));
            }
            proposals.Add(new AssistantSectionProposal(
                Cut(section.Title.Trim(), MaxProposalTitle), Cut(section.Instruction.Trim(), MaxProposalInstruction), sectionMode, blocks,
                sources.DistinctBy(s => (s.SourceId, s.Url)).Take(MaxProposalSources).ToList()));
            if (proposals.Count == MaxProposals)
                break;
        }
        return proposals;
    }

    private static bool IsWebAddress(string? url) =>
        url is { Length: <= 2000 } && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && !string.IsNullOrEmpty(uri.Host);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
