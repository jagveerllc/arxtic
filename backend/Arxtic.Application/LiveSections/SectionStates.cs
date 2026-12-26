using Arxtic.Application.Ai.Sections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;

namespace Arxtic.Application.LiveSections;

/// <summary>A section's state as people see it, and why, in a sentence, when it needs one.</summary>
public sealed record SectionStateView(LiveSectionState State, string? Reason);

/// <summary>
/// Works out what a section's header says (CONTRACTS C11): the section's own state, and, when that is nothing
/// pressing, whether anyone can say so. A section whose source was deleted or can't be read isn't up to date, and one
/// that only holds its placeholder isn't either, nor one that reads a section whose update waits for a person. Every
/// view of a section goes through here.
/// </summary>
public sealed class SectionStates(ISourceRepository sources, IDocumentRepository documents, ILiveSectionRepository sections)
{
    public const string NoSource = "It reads no source, so there is nothing to check it against.";
    public const string SourceDeleted = "A source it read was deleted.";
    public const string WaitsForPeople = "Suggestions people made in it have to be accepted or rejected first.";
    public const string PlanLimit =
        "It came back when the workspace already had all the live sections its plan includes. Resume it once there is room.";
    public const string Kept = "Someone kept this text when its source changed. An update is suggested once the source says something new.";

    /// <summary>The sources these sections read, by ID; one that was deleted is missing.</summary>
    public async Task<IReadOnlyDictionary<Guid, Source>> SourcesOfAsync(IReadOnlyList<LiveSection> list, CancellationToken cancellationToken) =>
        (await sources.ListByIdsAsync([.. list.SelectMany(s => s.SourceIds(enabledOnly: false)).Distinct()], cancellationToken))
        .ToDictionary(s => s.Id);

    /// <summary>Since when all it reads outside Arxtic has been checked: null while one source never was, or there is nothing to check.</summary>
    public static DateTime? CheckedAt(LiveSection section, IReadOnlyDictionary<Guid, Source> read)
    {
        var times = section.SourceIds().Select(id => read.GetValueOrDefault(id))
            .Where(s => s?.ConnectorType.HoldsItsContent() != true).Select(s => s?.LastReadAtUtc).ToList();
        return times.Count == 0 || times.Contains(null) ? null : times.Min();
    }

    /// <summary>Each section's state, given the sources it reads (<see cref="SourcesOfAsync"/>).</summary>
    public async Task<IReadOnlyDictionary<Guid, SectionStateView>> OfAsync(
        IReadOnlyList<LiveSection> list, IReadOnlyDictionary<Guid, Source> read, CancellationToken cancellationToken)
    {
        var states = new Dictionary<Guid, SectionStateView>();
        var upstream = await UpstreamAsync(list, cancellationToken);
        foreach (var document in list.GroupBy(s => s.DocumentId))
        {
            var projection = document.Any(s => !Pressing(s.State)) ? await ProjectionAsync(document.Key, cancellationToken) : null;
            foreach (var section in document)
                states[section.Id] = Of(section, read, projection, upstream);
        }
        return states;
    }

    private static SectionStateView Of(
        LiveSection section, IReadOnlyDictionary<Guid, Source> read, Projection? projection, IReadOnlyDictionary<Guid, LiveSection> upstream) => section.State switch
    {
        LiveSectionState.Failing => new(LiveSectionState.Failing, section.LastError),
        LiveSectionState.Stale => new(LiveSectionState.Stale, section.StaleReason),
        var state when Pressing(state) => new(state, null),
        var state when section.PausedForLimit => new(state, PlanLimit),
        _ when Problem(section, read) is { } problem => new(LiveSectionState.CannotCheck, problem),
        _ when IsEmpty(section, projection) => new(LiveSectionState.NotFilled, null),
        LiveSectionState.UpdateDue => new(LiveSectionState.UpdateDue, section.WaitingForPeople ? WaitsForPeople : null),
        _ when WaitingInput(section, upstream, []) is { } input => new(
            LiveSectionState.WaitingOnInput, $"It reads {input.Title}, which waits for someone to review an update."),
        LiveSectionState.KeptAsWritten => new(LiveSectionState.KeptAsWritten, Kept),
        var state => new(state, null)
    };

    /// <summary>What the section says about itself comes first: a run, a failure, a change to review, a changed input.</summary>
    private static bool Pressing(LiveSectionState state) =>
        state is LiveSectionState.Running or LiveSectionState.Failing or LiveSectionState.ChangesWaiting or LiveSectionState.Stale;

    private static string? Problem(LiveSection section, IReadOnlyDictionary<Guid, Source> read)
    {
        var ids = section.SourceIds().ToList();
        if (ids.Count == 0)
            return section.UpstreamSectionIds().Any() ? null : NoSource;
        if (ids.Any(id => !read.ContainsKey(id)))
            return SourceDeleted;
        var unreadable = ids.Select(id => read[id]).Where(s => s.IsUnreadable).ToList();
        return unreadable.Count switch
        {
            0 => null,
            1 => $"{unreadable[0].Name} can't be read. {unreadable[0].LastError}",
            _ => $"{unreadable.Count} of its sources can't be read: {string.Join(", ", unreadable.Select(s => s.Name))}."
        };
    }

    /// <summary>These sections and every section they read, directly or through others, by ID.</summary>
    private async Task<IReadOnlyDictionary<Guid, LiveSection>> UpstreamAsync(IReadOnlyList<LiveSection> list, CancellationToken cancellationToken)
    {
        var known = list.ToDictionary(s => s.Id);
        IReadOnlyList<LiveSection> last = list;
        while (last.SelectMany(s => s.UpstreamSectionIds()).Where(id => !known.ContainsKey(id)).Distinct().ToList() is { Count: > 0 } next)
        {
            last = await sections.ListByIdsAsync(next, cancellationToken);
            foreach (var section in last)
                known[section.Id] = section;
        }
        return known;
    }

    /// <summary>The first section it reads that has an update to review, or itself reads one that has.</summary>
    private static LiveSection? WaitingInput(LiveSection section, IReadOnlyDictionary<Guid, LiveSection> known, HashSet<Guid> seen) =>
        section.UpstreamSectionIds().Where(seen.Add).Select(id => known.GetValueOrDefault(id)).OfType<LiveSection>()
            .Where(s => s.Status != LiveSectionStatus.Detached)
            .FirstOrDefault(s => s.State == LiveSectionState.ChangesWaiting || WaitingInput(s, known, seen) is not null);

    private static bool IsEmpty(LiveSection section, Projection? projection) =>
        projection is not null && SectionLayout.OnlyPlaceholder(
            projection.BlocksOf(section.Id).Select(b => new SectionBlock(b.Id, b.Type, b.Markdown, b.Text, b.Hash)).ToList(), section.Title);

    private async Task<Projection?> ProjectionAsync(Guid documentId, CancellationToken cancellationToken)
    {
        try
        {
            return await documents.GetProjectionAsync(documentId, cancellationToken);
        }
        catch (FormatException)
        {
            return null; // Written by another version; the collab service writes it again on the next edit.
        }
    }
}
