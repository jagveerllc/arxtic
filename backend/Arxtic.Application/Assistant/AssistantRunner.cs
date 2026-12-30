using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Answers;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Queries;
using Arxtic.Application.Documents.Search;
using Arxtic.Application.LiveSections.Queries;
using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Tools;
using Arxtic.Application.Usage;
using Arxtic.Domain.Assistant;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Assistant;

/// <summary>What the queue runs: the stored run, and what the request named that the table doesn't keep.</summary>
/// <param name="Unasked">
/// Nobody asked (a weekly check, C12.3): its model calls count toward the background's daily cap, and its corrections, only
/// outside live sections, are told to the people responsible for the document.
/// </param>
public sealed record AssistantStart(
    Guid RunId, Guid UserId, IReadOnlyList<string> Selection, IReadOnlyList<Guid> SourceIds, bool Unasked = false);

/// <summary>
/// Runs one assistant request in the API process (CONTRACTS C28): the person's read-only tools, the loop, each model
/// call metered, and what it produced turned into the person's own changes.
/// <list type="bullet">
/// <item><b>Metering.</b> Before each model call, <c>ai_tokens</c> are held (the prompt plus 8,192 output tokens), and
/// the call counts toward the workspace's daily cap. The person who asked is charged what all the calls used once the
/// request succeeded. One that fails or is stopped is free.</item>
/// <item><b>Edits</b> always become an Assistant suggestion through <see cref="EditProposer"/>, checked in the
/// validator's Assistant mode: a refine is limited to the selection, other requests to the document outside live
/// sections, or to one live section when every edit is in it; never superseding anything.</item>
/// <item><b>A draft</b> creates the document as the person (titled from the prompt, then from the model's title), and
/// its content waits as one suggestion. Proposed live sections are only stored; the panel creates them as the person.</item>
/// <item><b>Ends.</b> Within <see cref="AssistantOptions.MaxDuration"/> of the request; a cancel stops it at once in this
/// process and at its next step elsewhere. Failures keep a message for the person and never internals.</item>
/// </list>
/// </summary>
public sealed class AssistantRunner(
    Purchases purchases,
    IAssistantRunRepository runs,
    IUserRepository users,
    IWorkspaceRepository workspaces,
    IToolRegistry registry,
    IMediator mediator,
    ICollabClient collab,
    EditProposer proposer,
    AiGenerationGate gate,
    IAiClient ai,
    IUsageMeter usage,
    ModelCallCaps modelCalls,
    WorkspaceAnswerer answerer,
    DocumentShareGrants shares,
    AiModels models,
    IOptions<AssistantOptions> options,
    TimeProvider time,
    ILogger<AssistantRunner> logger)
{
    public const string TooLongMessage = "The assistant took too long and stopped. Try a narrower request.";
    public const string StoppedMessage = "The assistant stopped before it finished. Try again.";

    /// <param name="cancel">The person's cancel, in this process.</param>
    /// <param name="stopping">The process stopping.</param>
    public async Task RunAsync(AssistantStart start, CancellationToken cancel, CancellationToken stopping)
    {
        var run = await runs.GetByIdAsync(start.RunId, CancellationToken.None);
        if (run is not null && !run.IsFinished)
            await RunAsync(run, start, cancel, stopping);
    }

    /// <summary>Runs <paramref name="run"/>, which a weekly check doesn't store.</summary>
    public async Task RunAsync(AssistantRun run, AssistantStart start, CancellationToken cancel, CancellationToken stopping)
    {
        var remaining = run.CreatedAt + AssistantOptions.MaxDuration - Now();
        if (remaining <= TimeSpan.Zero)
        {
            run.Fail("The assistant was too busy to answer in time. Try again.", Now());
            await TrySaveAsync(run);
            return;
        }
        using var deadline = new CancellationTokenSource(remaining, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, deadline.Token, stopping);
        var ct = linked.Token;
        try
        {
            await RunCoreAsync(run, start, ct);
        }
        catch (OperationCanceledException) when (run.IsFinished)
        {
            // Cancelled (or ended) elsewhere: the row says so already.
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            run.Cancel(Now());
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            run.Fail(TooLongMessage, Now());
        }
        catch (OperationCanceledException)
        {
            run.Fail(StoppedMessage, Now());
        }
        catch (Exception ex) when (Describe(ex) is { } message)
        {
            if (ex is not (AssistantFailedException or ProblemException or ToolException))
                logger.LogError(ex, "Assistant request {RunId} failed", run.Id);
            else
                logger.LogInformation("Assistant request {RunId} failed: {Message}", run.Id, ex.Message);
            run.Fail(message, Now());
        }
        await TrySaveAsync(run);
        logger.LogInformation("Assistant request {RunId}: {Status} after {Steps} steps and {Calls} model calls", run.Id, run.Status, run.Steps, run.ModelCalls);
    }

    private async Task RunCoreAsync(AssistantRun run, AssistantStart start, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(run.UserId, ct) ?? throw new AssistantFailedException("Your account wasn't found.");
        var workspace = await workspaces.GetByIdAsync(run.WorkspaceId, ct) ?? throw new AssistantFailedException("The workspace wasn't found.");
        // The plan may have changed since the request: the ai feature again, and who is charged (the person asking).
        await gate.AuthorizeAsync(workspace.Id, $"assistant request {run.Id}", user.Id, ct);
        await purchases.RequireAsync(AssistantAdmission.PurchasedPart, user.Sub, ct);
        var name = user.DisplayName;
        var caller = new ToolCaller(user.Sub, user.Id, name, workspace.Id, workspace.Slug, ToolScope.Read, ToolClient.Assistant,
            start.Unasked ? "Weekly check" : $"Arxtic for {name}", null);
        // The model the person chose when asking (C51), if the server still offers it; otherwise the default.
        var model = models.Find(run.ModelName) ?? models.Default;
        run.RecordModel(model.Id);
        await using var metered = new MeteredModel(this, ai, usage, modelCalls, run, workspace, user, model,
            start.Unasked ? ModelCaller.LiveSections : ModelCaller.Assistant);

        if (run.Mode == AssistantMode.Workspace)
        {
            // Ask your workspace (C49): no document and no tools, passages from the workspace's documents.
            var member = await workspaces.GetMemberAsync(workspace.Id, user.Id, ct)
                         ?? throw new AssistantFailedException("You are no longer a member of this workspace.");
            var hidden = await shares.HiddenFromAsync(workspace.Id, user.Id, member.Role, ct);
            var question = new WorkspaceQuestion(
                run.Id, new SearchScope(workspace.Id, run.ProjectId, hidden) { Reader = user.Id }, run.Prompt, await TurnsAsync(run, ct));
            var answered = await answerer.AnswerAsync(question, metered, new Observer(this, run), ct);
            run.Succeed(answered.Answer, answered.Citations, null, null, [], Now(), answered.AllowedLinks);
            metered.Charge();
            return;
        }

        Guid documentId;
        if (run.Mode == AssistantMode.Draft)
        {
            var created = await mediator.Send(new CreateDocumentCommand(user.Sub, workspace.Slug, run.ProjectId!.Value, DraftTitle(run.Prompt), null), ct);
            run.AttachCreatedDocument(created.Id);
            await SaveAsync(run);
            documentId = created.Id;
        }
        else
        {
            documentId = run.DocumentId!.Value;
        }

        var reader = new ToolAssistantReader(registry, caller);
        var (context, projection) = await ContextAsync(run, start, documentId, caller, reader, ct);
        var loop = new AssistantLoop(reader, metered, new Observer(this, run), AssistantLimits.From(options.Value));
        var result = await loop.RunAsync(context, ct);

        Guid? suggestionId = null;
        AssistantEditOutcome? outcome = null;
        string? answer = result.Answer;
        if (run.Mode == AssistantMode.Draft)
        {
            (suggestionId, outcome) = await DraftAsync(caller, documentId, result, ct);
            answer = null;
        }
        else if (result.Edits.Count > 0)
        {
            (suggestionId, outcome) = await ProposeAsync(caller, documentId, run.Mode, start, projection, result, ct);
            answer ??= result.Summary;
        }
        run.Succeed(answer, result.Citations, suggestionId, outcome, result.Proposals, Now(), result.AllowedLinks ?? []);
        metered.Charge();
    }

    /// <summary>The first prompt's material: the document's head, the selection, the chosen sources and earlier turns.</summary>
    private async Task<(AssistantContext Context, Projection Projection)> ContextAsync(
        AssistantRun run, AssistantStart start, Guid documentId, ToolCaller caller, ToolAssistantReader reader, CancellationToken ct)
    {
        var document = await mediator.Send(new GetDocumentQuery(caller.Sub, caller.WorkspaceSlug, documentId), ct);
        var projection = await ProjectionAsync(documentId, ct);
        var sections = (await mediator.Send(new ListLiveSectionsQuery(caller.Sub, caller.WorkspaceSlug, documentId), ct))
            .Where(s => projection.Section(s.Id) is not null)
            .Select(s => new AssistantLiveSection(s.Id, s.Title, s.Mode.ToString(), s.State.ToString())).ToList();
        var head = new AssistantDocumentHead(document.Id, document.Title, document.Brief,
            projection.Outline.Take(200).Select(o => new AssistantHeading(o.Block, Math.Clamp(o.Level, 1, 6), o.Text)).ToList(), sections);

        IReadOnlyList<AssistantBlock> selection = [];
        if (run.Mode == AssistantMode.Refine)
        {
            var selected = projection.Blocks.Where(b => start.Selection.Contains(b.Id, StringComparer.Ordinal)).ToList();
            if (selected.Count == 0)
                throw new AssistantFailedException("The selected text isn't in the document any more. Select it again.");
            if (selected.Select(b => b.SectionId).Distinct().Count() > 1)
                throw new AssistantFailedException("Select text inside one live section, or outside live sections, not both.");
            selection = selected.Select(b => new AssistantBlock(b.Id, b.Type, b.SectionId, b.Markdown, b.Hash)).ToList();
        }

        var sources = new List<AssistantSourcePart>();
        if (start.SourceIds.Count > 0)
        {
            var perSource = options.Value.SourceTokenBudget * 4 / start.SourceIds.Count;
            foreach (var sourceId in start.SourceIds)
            {
                try
                {
                    sources.Add(await reader.ReadSourceAsync(documentId, sourceId, null, perSource, run.Prompt, ct));
                }
                catch (ToolException refusal)
                {
                    logger.LogInformation("Assistant request {RunId} skips chosen source {SourceId}: {Code}", run.Id, sourceId, refusal.Code);
                }
            }
        }

        return (new AssistantContext(run.Mode, run.Prompt, head, selection, sources, await TurnsAsync(run, ct)), projection);
    }

    /// <summary>The conversation's earlier turns that answered, oldest first (at most <see cref="AssistantOptions.MaxTurns"/>).</summary>
    private async Task<IReadOnlyList<AssistantTurn>> TurnsAsync(AssistantRun run, CancellationToken ct)
    {
        var turns = new List<AssistantTurn>();
        for (var previousId = run.PreviousRunId; previousId is { } id && turns.Count < AssistantOptions.MaxTurns;)
        {
            var previous = await runs.ReadAsync(id, ct);
            if (previous is null || previous.UserId != run.UserId || previous.WorkspaceId != run.WorkspaceId)
                break;
            if (previous.Status == AssistantRunStatus.Succeeded)
                turns.Add(new AssistantTurn(previous.Prompt, previous.AnswerMarkdown ?? "(No answer.)"));
            previousId = previous.PreviousRunId;
        }
        turns.Reverse();
        return turns;
    }

    private async Task<Projection> ProjectionAsync(Guid documentId, CancellationToken ct)
    {
        try
        {
            return await collab.GetProjectionAsync(documentId, ct);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
    }

    /// <summary>
    /// The edits as one Assistant suggestion: a refine's on its selection; otherwise one live section's when every edit
    /// is in it, else the document outside live sections (always for a weekly check). A block the model didn't read gets its
    /// hash now.
    /// </summary>
    private async Task<(Guid?, AssistantEditOutcome)> ProposeAsync(
        ToolCaller caller, Guid documentId, AssistantMode mode, AssistantStart start, Projection projection, AssistantResult result,
        CancellationToken ct)
    {
        var blocks = projection.Blocks.ToDictionary(b => b.Id, StringComparer.Ordinal);
        var edits = result.Edits.Select(e => new ProposedEdit(e.Op, e.Block, e.Markdown,
            e.BaseHash ?? blocks.GetValueOrDefault(e.Block)?.Hash, e.Citations)).ToList();
        Guid? sectionId = null;
        if (mode != AssistantMode.Refine && !start.Unasked)
        {
            var owners = result.Edits.Select(e => blocks.GetValueOrDefault(e.Block)?.SectionId).Distinct().ToList();
            if (owners is [{ } only])
                sectionId = only;
        }
        var summary = result.Summary ?? mode switch
        {
            AssistantMode.Refine => "Refined the selection.",
            AssistantMode.Check => "Corrected what the sources contradict.",
            _ => "Suggested by the assistant."
        };
        var proposal = new EditProposal(documentId, sectionId, summary, edits, mode == AssistantMode.Refine ? start.Selection : null, start.Unasked);
        // Like an agent, a weekly check works on its own: the people responsible for the document are told.
        var outcome = await proposer.ProposeAsync(caller, start.Unasked ? PatchAuthor.Agent : PatchAuthor.Assistant, proposal, direct: false, ct);
        return (outcome.SuggestionId, Outcome(edits.Count, edits.Select(e => e.Block).ToList(), outcome));
    }

    /// <summary>The draft's content as one suggestion replacing the new document's empty paragraph, then its title.</summary>
    private async Task<(Guid?, AssistantEditOutcome)> DraftAsync(ToolCaller caller, Guid documentId, AssistantResult result, CancellationToken ct)
    {
        var projection = await ProjectionAsync(documentId, ct);
        var first = projection.Blocks.FirstOrDefault(b => b.SectionId is null)
                    ?? throw new AssistantFailedException("The new document has no place for the draft.");
        var citations = result.Citations.Where(c => c is { Verified: true, SourceId: not null })
            .Select(c => new PatchCitation(c.SourceId!.Value.ToString(), c.Quote)).Take(10).ToList();
        var title = DraftTitle(result.Summary ?? "");
        var edit = new ProposedEdit(PatchOp.Replace, first.Id, result.Answer, first.Hash, citations);
        var outcome = await proposer.ProposeAsync(caller, PatchAuthor.Assistant,
            new EditProposal(documentId, null, $"Draft written by the assistant.", [edit]), direct: false, ct);
        if (!string.IsNullOrWhiteSpace(result.Summary))
        {
            try
            {
                await mediator.Send(new UpdateDocumentCommand(caller.Sub, caller.WorkspaceSlug, documentId, title, null, null), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't title the assistant's draft {DocumentId}", documentId);
            }
        }
        return (outcome.SuggestionId, Outcome(1, [first.Id], outcome));
    }

    private static AssistantEditOutcome Outcome(int proposed, IReadOnlyList<string> blocks, ProposalResult result)
    {
        string BlockOf(int i) => i >= 0 && i < blocks.Count ? blocks[i] : "";
        var notes = result.Dropped.Select(d => new AssistantEditNote(d.Edit, BlockOf(d.Edit), "dropped", d.Reason))
            .Concat(result.Conflicts.Select(c => new AssistantEditNote(c.Edit, BlockOf(c.Edit), "conflict", c.Reason)))
            .Concat(result.Flagged.SelectMany(f => f.Reasons.Select(r => new AssistantEditNote(f.Edit, BlockOf(f.Edit), "flagged", r))))
            .Take(100).ToList();
        return new AssistantEditOutcome(proposed, result.Applied.Count, notes);
    }

    /// <summary>A title from free text: its first line, at most 80 characters at a word, else "Draft".</summary>
    internal static string DraftTitle(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim().TrimStart('#').Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (line.Length > 80)
        {
            var cut = line.LastIndexOf(' ', 80);
            line = (cut > 20 ? line[..cut] : line[..80]).TrimEnd(',', ';', ':', '.') + "…";
        }
        return line.Length == 0 ? "Draft" : line;
    }

    /// <summary>What the person reads when a request fails: the message of a refusal meant for them, else a general one.</summary>
    internal static string Describe(Exception ex) => ex switch
    {
        AssistantFailedException failed => failed.Message,
        RuleException { Status: 404 } => "The document isn't available any more.",
        RuleException { Status: 403 } => "You can't change this document any more.",
        ProblemException problem when problem.Status < 500 || problem is CollabUnavailableException => problem.Message,
        ToolException tool when tool.Code != ToolErrors.Internal => tool.Message,
        GenerationSkippedException => "Nobody in this workspace can be charged for the assistant.",
        AiAnswerException { Declined: true } => "The AI model declined to answer this. Try asking it differently.",
        HttpRequestException or TimeoutException => "The AI provider couldn't be reached or returned an error. Try again.",
        _ => "Something went wrong. Try again."
    };

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Saves the run. A cancel (or the stale clean-up) saved meanwhile: the run was reloaded as it is now, and the
    /// request stops.
    /// </summary>
    private async Task SaveAsync(AssistantRun run)
    {
        try
        {
            await runs.SaveChangesAsync(CancellationToken.None);
        }
        catch (ConflictException) when (run.IsFinished)
        {
            throw new OperationCanceledException("The assistant request was stopped.");
        }
    }

    private async Task TrySaveAsync(AssistantRun run)
    {
        try
        {
            await runs.SaveChangesAsync(CancellationToken.None);
        }
        catch (ConflictException)
        {
            // Cancelled at the same moment: the cancel stands.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't save assistant request {RunId}", run.Id);
        }
    }

    private sealed class Observer(AssistantRunner runner, AssistantRun run) : IAssistantObserver
    {
        public async Task StepAsync(string tool, string label, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            run.RecordStep(tool, label);
            await runner.SaveAsync(run);
        }
    }

    /// <summary>
    /// A request's model calls (C28.5). Each holds its tokens and counts towards the workspace's daily cap before it is
    /// made. Nothing is charged before <see cref="Charge"/>. <paramref name="caller"/> is whose daily cap they count toward.
    /// </summary>
    private sealed class MeteredModel(
        AssistantRunner runner, IAiClient ai, IUsageMeter usage, ModelCallCaps modelCalls, AssistantRun run, Workspace workspace, User user,
        AiModel model, ModelCaller caller)
        : IAssistantModel, IAsyncDisposable
    {
        private readonly List<UsageHold> _holds = [];
        private readonly List<long> _tokens = [];

        public async Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken)
        {
            await modelCalls.RequireBelowAsync(workspace, caller, cancellationToken);
            var prompt = AiTokenEstimate.Of(request.Instruction.Length + request.Prompt.Length);
            var expected = model.Reserve(prompt, request.MaxOutput);
            _holds.Add(await usage.ReserveTokensAsync(
                workspace, user.Sub, expected, $"assistant-run:{run.Id}:{_holds.Count + 1}", cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (!await modelCalls.TryCountAsync(workspace, caller, cancellationToken))
                throw modelCalls.LimitReached(caller);

            AiUsage? used = null;
            try
            {
                var answer = await ai.AskAsync(request with { Model = model }, cancellationToken);
                used = answer.Usage;
                return answer;
            }
            catch (AiAnswerException ex)
            {
                // The model answered, unusably. Another call may repair it, and then the request pays for both.
                used = ex.Usage;
                throw;
            }
            finally
            {
                _tokens.Add(model.Weigh(used) ?? expected);
                run.RecordModelCall(used?.Input ?? prompt, used?.Output ?? 0);
                // A cancel saved meanwhile stops the request here.
                await runner.SaveAsync(run);
            }
        }

        /// <summary>The request has something for the person: it is charged what its calls used.</summary>
        public void Charge()
        {
            for (var i = 0; i < _tokens.Count; i++)
                _holds[i].Use(_tokens[i]);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var hold in _holds)
                await hold.DisposeAsync();
        }
    }
}
