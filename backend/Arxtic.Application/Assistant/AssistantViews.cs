using Arxtic.Domain.Assistant;

namespace Arxtic.Application.Assistant;

/// <summary>A citation as the panel shows it: a chip with the label, the quote, and whether it was verified.</summary>
public sealed record AssistantCitationView(
    string Key, string Quote, bool Verified, string? Label, Guid? SourceId, Guid? DocumentId, string? BlockId, string? Url)
{
    public static AssistantCitationView From(AssistantCitation c) => new(c.Key, c.Quote, c.Verified, c.Label, c.SourceId, c.DocumentId, c.BlockId, c.Url);
}

/// <summary>A source of a proposed live section: <c>{sourceId}</c> or <c>{url}</c> (C28.5 <c>SectionProposal</c>).</summary>
public sealed record AssistantProposalSourceView(Guid? SourceId, string? Url);

public sealed record AssistantSectionProposalView(
    string Title, string Instruction, string Mode, IReadOnlyList<string> Blocks, IReadOnlyList<AssistantProposalSourceView> Sources)
{
    public static AssistantSectionProposalView From(AssistantSectionProposal p) =>
        new(p.Title, p.Instruction, p.Mode, p.Blocks, p.Sources.Select(s => new AssistantProposalSourceView(s.SourceId, s.Url)).ToList());
}

/// <summary>
/// <c>AssistantRun</c> (CONTRACTS C28.5), with what the panel also shows: the steps taken, what became of edits that
/// didn't go in, and why a run failed. Shown only to the person who asked. <see cref="AllowedLinks"/>: the only
/// addresses the answer may link to (C28.3). <see cref="ProjectId"/>: a draft's project, or the project a question to the
/// workspace was limited to (C49). <see cref="Model"/>: the model it ran with (C51).
/// </summary>
public sealed record AssistantRunView(
    Guid Id,
    AssistantMode Mode,
    AssistantRunStatus Status,
    string Prompt,
    Guid? DocumentId,
    string? Answer,
    IReadOnlyList<AssistantCitationView> Citations,
    Guid? SuggestionId,
    AssistantEditOutcome? Edits,
    Guid? CreatedDocumentId,
    IReadOnlyList<AssistantSectionProposalView> Proposals,
    int Steps,
    IReadOnlyList<AssistantStepEntry> StepLog,
    string? Error,
    Guid? PreviousRunId,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    IReadOnlyList<string> AllowedLinks,
    Guid? ProjectId,
    string? Model = null)
{
    public static AssistantRunView From(AssistantRun run) => new(
        run.Id, run.Mode, run.Status, run.Prompt, run.DocumentId, run.AnswerMarkdown,
        run.Citations.Select(AssistantCitationView.From).ToList(), run.SuggestionId, run.EditOutcome, run.CreatedDocumentId,
        run.Proposals.Select(AssistantSectionProposalView.From).ToList(), run.Steps, run.StepLog, run.Error, run.PreviousRunId,
        run.CreatedAt, run.CompletedAt, run.AllowedLinks, run.ProjectId, run.ModelName);
}
