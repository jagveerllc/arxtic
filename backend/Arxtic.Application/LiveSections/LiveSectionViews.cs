using System.Globalization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;

namespace Arxtic.Application.LiveSections;

/// <summary>
/// A live section (CONTRACTS C12 <c>LiveSection</c>). <see cref="StateReason"/>: why it is in that state, when it needs
/// one (<see cref="SectionStates"/>). <see cref="NextRunAt"/>: when a pending change of its inputs is due to run.
/// <see cref="Model"/>: the model chosen for its runs (C51), null for the server's default.
/// </summary>
public sealed record LiveSectionView(
    Guid Id,
    Guid DocumentId,
    string Title,
    string Instruction,
    LiveSectionMode Mode,
    ChangesMode Changes,
    RhythmView Rhythm,
    AddPosition AddPosition,
    LiveSectionStatus Status,
    LiveSectionState State,
    string? StateReason,
    DateTime? NextRunAt,
    IReadOnlyList<SectionInputView> Inputs,
    DateTime? CheckedAt,
    DateTime? LastRunAt,
    DateTime? LastChangedAt,
    IReadOnlyList<Guid> PendingSuggestionIds,
    string? Model = null);

/// <summary>Which document something listed for the whole workspace is in.</summary>
public sealed record DocumentPlace(Guid Id, string Title, Guid ProjectId)
{
    public static DocumentPlace Of(Document document) => new(document.Id, document.Title, document.ProjectId);
}

/// <summary>And which of its live sections.</summary>
public sealed record SectionPlace(Guid Id, string Title)
{
    public static SectionPlace Of(LiveSection section) => new(section.Id, section.Title);
}

/// <summary>A section that reads a source.</summary>
public sealed record SourceReaderView(DocumentPlace Document, SectionPlace Section);

/// <summary><c>time</c> is <c>HH:mm</c> (Daily and Weekly), <c>weekday</c> a day name (Weekly).</summary>
public sealed record RhythmView(RhythmKind Kind, string? Time, DayOfWeek? Weekday, string Timezone)
{
    public static RhythmView From(SectionRhythm rhythm) => new(
        rhythm.Kind,
        rhythm.Time?.ToString("HH:mm", CultureInfo.InvariantCulture),
        rhythm.Weekday,
        rhythm.TimeZone);
}

/// <summary>An input (C12 <c>SectionInput</c>): a source or an upstream section, with its current name.</summary>
public sealed record SectionInputView(SectionInputKind Kind, Guid? SourceId, Guid? SectionId, string Name, bool Enabled);

/// <summary>One run (C12 <c>SectionRun</c>). <c>tokens</c> is prompt plus output, summaries included.</summary>
public sealed record SectionRunView(
    Guid Id,
    Guid SectionId,
    TriggerType Trigger,
    SectionRunStatus Status,
    DateTime StartedAt,
    DateTime? CompletedAt,
    string? Model,
    long Tokens,
    Guid? SuggestionId,
    string? Error)
{
    public static SectionRunView From(SectionRun run) => new(
        run.Id, run.SectionId, run.Trigger, run.Status, run.StartedAt, run.CompletedAt, run.ModelName,
        run.PromptTokens + run.OutputTokens, run.SuggestionId, run.Error);
}

/// <summary>Builds section views: input names from the sources and upstream sections, and the waiting suggestions.</summary>
public sealed class LiveSectionViewBuilder(
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    SectionStates states)
{
    public const string RemovedSourceName = "Removed source";
    public const string RemovedSectionName = "Removed section";

    public async Task<LiveSectionView> ViewAsync(LiveSection section, CancellationToken cancellationToken) =>
        (await ViewsAsync([section], cancellationToken))[0];

    public async Task<IReadOnlyList<LiveSectionView>> ViewsAsync(IReadOnlyList<LiveSection> list, CancellationToken cancellationToken)
    {
        var sources = await states.SourcesOfAsync(list, cancellationToken);
        var shown = await states.OfAsync(list, sources, cancellationToken);

        var upstreamIds = list.SelectMany(s => s.UpstreamSectionIds(enabledOnly: false)).Distinct().ToList();
        var known = list.ToDictionary(s => s.Id, s => s.Title);
        var missing = upstreamIds.Where(id => !known.ContainsKey(id)).ToList();
        foreach (var upstream in await sections.ListByIdsAsync(missing, cancellationToken))
            known[upstream.Id] = upstream.Title;

        var pending = await suggestions.ListPendingIdsBySectionsAsync(list.Select(s => s.Id).ToList(), cancellationToken);

        return list.Select(section => new LiveSectionView(
            section.Id,
            section.DocumentId,
            section.Title,
            section.Instruction,
            section.Mode,
            section.Changes,
            RhythmView.From(section.Rhythm),
            section.AddPosition,
            section.Status,
            shown[section.Id].State,
            shown[section.Id].Reason,
            section.DueAt,
            section.Inputs.Select(i => i.Kind == SectionInputKind.Source
                    ? new SectionInputView(i.Kind, i.SourceId, null, sources.GetValueOrDefault(i.TargetId)?.Name ?? RemovedSourceName, i.Enabled)
                    : new SectionInputView(i.Kind, null, i.UpstreamSectionId, known.GetValueOrDefault(i.TargetId, RemovedSectionName), i.Enabled))
                .ToList(),
            SectionStates.CheckedAt(section, sources),
            section.LastRunAt,
            section.LastChangedAt,
            pending.GetValueOrDefault(section.Id) ?? [],
            section.AiModel)).ToList();
    }
}
