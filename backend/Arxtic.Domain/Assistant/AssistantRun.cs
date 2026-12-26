using Jagveer.Platform.Contracts.Problems;
using System.Text.Json.Serialization;

namespace Arxtic.Domain.Assistant;

/// <summary>
/// What the assistant is asked to do (CONTRACTS C28.1). Serialized as <c>ask</c>, <c>refine</c>, <c>draft</c>,
/// <c>suggest_sections</c>, <c>check</c>, <c>workspace</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AssistantMode>))]
public enum AssistantMode
{
    /// <summary>Answers questions about the document and its sources, with citations.</summary>
    [JsonStringEnumMemberName("ask")] Ask,

    /// <summary>Rewrites a selection, as one suggestion on its blocks.</summary>
    [JsonStringEnumMemberName("refine")] Refine,

    /// <summary>Writes a new document from a prompt and chosen sources, and proposes live sections.</summary>
    [JsonStringEnumMemberName("draft")] Draft,

    /// <summary>Proposes live sections for the document.</summary>
    [JsonStringEnumMemberName("suggest_sections")] SuggestSections,

    /// <summary>
    /// Checks the document against its sources: what they contradict or show out of date, with citations, and the
    /// corrections as one suggestion.
    /// </summary>
    [JsonStringEnumMemberName("check")] Check,

    /// <summary>
    /// Ask your workspace (C49): a question answered from the workspace's documents (optionally one project's), with
    /// citations to documents and their blocks. No document of its own; it never changes anything.
    /// </summary>
    [JsonStringEnumMemberName("workspace")] Workspace
}

public enum AssistantRunStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>
/// A citation in an answer: the key the model used (<c>s1</c>, <c>d1</c> or a block ID of the document), the quote, and
/// whether the quote was found in what the run read (C28.3). <see cref="Label"/> names what it cites (a source's name,
/// a document's title); <see cref="SourceId"/>, <see cref="DocumentId"/> and <see cref="BlockId"/> say which.
/// </summary>
public sealed record AssistantCitation(
    string Key,
    string Quote,
    bool Verified,
    string? Label,
    Guid? SourceId,
    Guid? DocumentId,
    string? BlockId,
    string? Url);

/// <summary>One tool step of a run, as the stream shows it: the tool and a short label ("Reading the pricing page").</summary>
public sealed record AssistantStepEntry(string Tool, string Label);

/// <summary>A source a proposed live section would read: an existing source, or a web page to add.</summary>
public sealed record AssistantProposalSource(Guid? SourceId, string? Url);

/// <summary>
/// A live section the assistant proposes (C28.4): only a proposal. Creating it is the person's own request to the live
/// sections API.
/// </summary>
public sealed record AssistantSectionProposal(
    string Title,
    string Instruction,
    string Mode,
    IReadOnlyList<string> Blocks,
    IReadOnlyList<AssistantProposalSource> Sources);

/// <summary>What became of one proposed edit that didn't go in as asked: dropped, flagged or in conflict, and why.</summary>
public sealed record AssistantEditNote(int Edit, string Block, string Outcome, string Reason);

/// <summary>What became of the run's edits: how many went into the suggestion, and the rest.</summary>
public sealed record AssistantEditOutcome(int Proposed, int Applied, IReadOnlyList<AssistantEditNote> Notes);

/// <summary>
/// One request to the assistant (CONTRACTS C28.5, table <c>assistant_runs</c>): who asked what in which document, the
/// steps it took, the model calls and tokens it used, and what came of it (an answer with citations, a suggestion, a
/// created document, proposed live sections). Shown only to its user; pruned after 30 days.
/// </summary>
public sealed class AssistantRun
{
    public const int MaxPromptLength = 4000;
    public const int MaxAnswerLength = 4000;
    public const int MaxErrorLength = 500;
    public const int MaxModelNameLength = 200;

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid UserId { get; private set; }

    /// <summary>
    /// The document asked about; null for a draft (see <see cref="CreatedDocumentId"/>) and for a question to the
    /// workspace.
    /// </summary>
    public Guid? DocumentId { get; private set; }

    /// <summary>
    /// The project a draft goes into, or the one project a question to the workspace is limited to (null: every
    /// project); null for the other modes.
    /// </summary>
    public Guid? ProjectId { get; private set; }

    public AssistantMode Mode { get; private set; }
    public AssistantRunStatus Status { get; private set; }
    public string Prompt { get; private set; } = string.Empty;
    public string? AnswerMarkdown { get; private set; }
    public IReadOnlyList<AssistantCitation> Citations { get; private set; } = [];

    /// <summary>Tool steps taken.</summary>
    public int Steps { get; private set; }

    /// <summary>Model calls made, repairs included.</summary>
    public int ModelCalls { get; private set; }

    public long PromptTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public string? ModelName { get; private set; }
    public Guid? SuggestionId { get; private set; }
    public AssistantEditOutcome? EditOutcome { get; private set; }
    public Guid? CreatedDocumentId { get; private set; }
    public Guid? PreviousRunId { get; private set; }
    public IReadOnlyList<AssistantStepEntry> StepLog { get; private set; } = [];
    public IReadOnlyList<AssistantSectionProposal> Proposals { get; private set; } = [];

    /// <summary>
    /// The addresses its answer may link to (C28.3): those it links to that were in the prompt or in something read.
    /// The web app turns every other link in the answer into text.
    /// </summary>
    public IReadOnlyList<string> AllowedLinks { get; private set; } = [];

    /// <summary>Why it failed, in words for the person (never internals).</summary>
    public string? Error { get; private set; }

    public DateTime CreatedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }

    public bool IsFinished => Status != AssistantRunStatus.Running;

    private AssistantRun() { }

    public AssistantRun(
        Guid id, Guid workspaceId, Guid userId, Guid? documentId, Guid? projectId, AssistantMode mode, string prompt,
        Guid? previousRunId, DateTime createdAt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new RuleException(400, "A request needs a prompt.");
        if (prompt.Length > MaxPromptLength)
            throw new RuleException(400, $"A prompt is at most {MaxPromptLength} characters.");
        if (HasDocument(mode) != (documentId is not null))
            throw new ArgumentException("A draft and a question to the workspace have no document; every other mode has one.", nameof(documentId));
        Id = id;
        WorkspaceId = workspaceId;
        UserId = userId;
        DocumentId = documentId;
        ProjectId = projectId;
        Mode = mode;
        Prompt = prompt;
        PreviousRunId = previousRunId;
        Status = AssistantRunStatus.Running;
        CreatedAt = createdAt;
    }

    /// <summary>Whether a run of <paramref name="mode"/> is about one document: all but a draft and a question to the workspace.</summary>
    public static bool HasDocument(AssistantMode mode) => mode is not (AssistantMode.Draft or AssistantMode.Workspace);

    public void RecordModel(string model) => ModelName = Cut(model, MaxModelNameLength);

    /// <summary>A model call made (repairs included), with the tokens it used.</summary>
    public void RecordModelCall(long promptTokens, long outputTokens)
    {
        ModelCalls++;
        PromptTokens += Math.Max(0, promptTokens);
        OutputTokens += Math.Max(0, outputTokens);
    }

    /// <summary>A tool step, for the stream.</summary>
    public void RecordStep(string tool, string label)
    {
        Steps++;
        StepLog = [.. StepLog, new AssistantStepEntry(tool, Cut(label, 200))];
    }

    /// <summary>The draft's new document, created before the model writes it.</summary>
    public void AttachCreatedDocument(Guid documentId) => CreatedDocumentId = documentId;

    /// <summary>Ends the run with what it produced. A run cancelled meanwhile stays cancelled.</summary>
    public void Succeed(
        string? answer, IReadOnlyList<AssistantCitation> citations, Guid? suggestionId, AssistantEditOutcome? editOutcome,
        IReadOnlyList<AssistantSectionProposal> proposals, DateTime now, IReadOnlyList<string>? allowedLinks = null)
    {
        if (IsFinished)
            return;
        AnswerMarkdown = answer is null ? null : Cut(answer, MaxAnswerLength);
        AllowedLinks = answer is null ? [] : (allowedLinks ?? []).ToList();
        Citations = citations.ToList();
        SuggestionId = suggestionId;
        EditOutcome = editOutcome;
        Proposals = proposals.ToList();
        Status = AssistantRunStatus.Succeeded;
        CompletedAt = now;
    }

    /// <summary>Ends the run as failed with a message for the person. A finished run is left as it is.</summary>
    public void Fail(string message, DateTime now)
    {
        if (IsFinished)
            return;
        Error = Cut(message, MaxErrorLength);
        Status = AssistantRunStatus.Failed;
        CompletedAt = now;
    }

    /// <summary>Cancelled by its user. A finished run is left as it is; false then.</summary>
    public bool Cancel(DateTime now)
    {
        if (IsFinished)
            return false;
        Status = AssistantRunStatus.Cancelled;
        CompletedAt = now;
        return true;
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>The assistant's runs (Assistant context).</summary>
public interface IAssistantRunRepository
{
    Task<AssistantRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The same run as stored now, not tracked (a stream's or a cancel's view from another scope).</summary>
    Task<AssistantRun?> ReadAsync(Guid id, CancellationToken cancellationToken = default);

    Task AddAsync(AssistantRun run, CancellationToken cancellationToken = default);

    /// <summary>How many runs <paramref name="userId"/> started since <paramref name="since"/>.</summary>
    Task<int> CountStartedSinceAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="userId"/>'s newest run still Running that started after <paramref name="since"/>, or null (not
    /// tracked).
    /// </summary>
    Task<AssistantRun?> FindRunningAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default);

    /// <summary>
    /// <paramref name="userId"/>'s newest runs of <paramref name="mode"/> in <paramref name="workspaceId"/>, at most
    /// <paramref name="limit"/>, newest first (not tracked).
    /// </summary>
    Task<IReadOnlyList<AssistantRun>> ListRecentAsync(
        Guid userId, Guid workspaceId, AssistantMode mode, int limit, CancellationToken cancellationToken = default);

    /// <summary>Marks runs still Running that started before <paramref name="startedBefore"/> as Failed; how many.</summary>
    Task<int> FailStaleAsync(DateTime startedBefore, string message, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Deletes runs created before <paramref name="createdBefore"/>; how many.</summary>
    Task<int> PruneAsync(DateTime createdBefore, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
