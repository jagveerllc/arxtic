using Arxtic.Domain.Assistant;
using Jagveer.Platform.Runtime.Ai;

namespace Arxtic.Application.Assistant;

/// <summary>A block as the assistant reads it: its ID, type, live section, Markdown and hash (the edit's <c>baseHash</c>).</summary>
public sealed record AssistantBlock(string Id, string Type, Guid? SectionId, string Markdown, string Hash);

public sealed record AssistantLiveSection(Guid Id, string Title, string Mode, string State);

public sealed record AssistantDocumentPage(
    Guid Id, string Title, IReadOnlyList<AssistantBlock> Blocks, IReadOnlyList<AssistantLiveSection> Sections, string? NextCursor);

/// <summary>A live section's settings, its inputs (described), its recent runs (described) and its blocks.</summary>
public sealed record AssistantSectionInfo(
    Guid Id, string Title, string Instruction, string Mode, string State, IReadOnlyList<string> Inputs, IReadOnlyList<string> RecentRuns,
    IReadOnlyList<AssistantBlock> Blocks);

public sealed record AssistantSourceInfo(Guid Id, string Name, string Connector, string? Url);

/// <summary>A part of a source's latest successful snapshot; <see cref="NextCursor"/> continues it.</summary>
public sealed record AssistantSourcePart(Guid Id, string Name, string? Url, DateTimeOffset? FetchedAt, string Text, string? NextCursor);

public sealed record AssistantSearchHit(Guid DocumentId, string Title, string Snippet);

public sealed record AssistantHeading(string Block, int Level, string Text);

/// <summary>What the first prompt says about the document: its title, brief, outline and live sections.</summary>
public sealed record AssistantDocumentHead(
    Guid Id, string Title, string? Brief, IReadOnlyList<AssistantHeading> Outline, IReadOnlyList<AssistantLiveSection> Sections);

/// <summary>An earlier question and its answer in the same conversation (C28.5 <c>previousRunId</c>).</summary>
public sealed record AssistantTurn(string Question, string Answer);

/// <summary>
/// What a request starts from: the mode and the person's prompt, the document (for a draft, the new empty one), the
/// selection (refine), the sources the person chose (read into the first prompt) and earlier turns.
/// </summary>
public sealed record AssistantContext(
    AssistantMode Mode,
    string Prompt,
    AssistantDocumentHead Document,
    IReadOnlyList<AssistantBlock> Selection,
    IReadOnlyList<AssistantSourcePart> ChosenSources,
    IReadOnlyList<AssistantTurn> Turns);

/// <summary>
/// The assistant's read-only tools (C28.2, C28.3), as the person: the API's own Read tools (C26) in production, the
/// fixture in the eval. A refusal is a <see cref="Tools.ToolException"/>, which the loop shows the model as the
/// step's result.
/// </summary>
public interface IAssistantReader
{
    /// <summary>A page of the document, or of another document (<paramref name="documentId"/>) the person can read.</summary>
    Task<AssistantDocumentPage> ReadDocumentAsync(Guid documentId, string? fromBlock, CancellationToken cancellationToken);

    Task<AssistantSectionInfo> ReadSectionAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken);

    /// <summary>The sources of the document's project.</summary>
    Task<IReadOnlyList<AssistantSourceInfo>> ListSourcesAsync(Guid documentId, CancellationToken cancellationToken);

    Task<AssistantSourcePart> ReadSourceAsync(Guid documentId, Guid sourceId, string? cursor, int maxChars, CancellationToken cancellationToken);

    /// <summary>
    /// The same, saying what to look for (C43.4): with retrieval on, a long source's first part is then the passages most
    /// relevant to <paramref name="query"/>. A reader without retrieval reads the part as without it.
    /// </summary>
    Task<AssistantSourcePart> ReadSourceAsync(
        Guid documentId, Guid sourceId, string? cursor, int maxChars, string? query, CancellationToken cancellationToken) =>
        ReadSourceAsync(documentId, sourceId, cursor, maxChars, cancellationToken);

    Task<IReadOnlyList<AssistantSearchHit>> SearchAsync(string query, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// One model call of the loop. Production meters each (reserve before, commit on every way out, C28.5) and counts it
/// toward the workspace's daily cap; the eval calls the client as it is.
/// </summary>
public interface IAssistantModel
{
    Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken);
}

/// <summary>Told of each tool step before it runs (the stream's <c>step</c> event), and may stop the run (a cancel).</summary>
public interface IAssistantObserver
{
    Task StepAsync(string tool, string label, CancellationToken cancellationToken);
}
