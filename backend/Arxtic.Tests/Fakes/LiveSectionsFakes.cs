using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Accounts;
using Jagveer.Platform.Runtime.Ai;
using Jagveer.Platform.Runtime.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Fakes;

/// <summary>
/// Live sections, items and suggestions in memory. The queries that join other contexts' tables in PostgreSQL read
/// the in-memory documents, projections, sources and projects given here instead (any left null match nothing).
/// </summary>
public sealed class LiveSectionStore
{
    public List<LiveSection> Sections { get; } = [];
    public List<LiveSectionItem> Items { get; } = [];
    public List<Suggestion> Suggestions { get; } = [];

    /// <summary>What the projections say pending suggestions change (C5 <c>changes</c>).</summary>
    public List<SuggestionChange> SuggestionChanges { get; } = [];

    /// <summary>The workspaces' own templates (C14.1).</summary>
    public InMemoryWorkspaceTemplateRepository WorkspaceTemplates { get; } = new();

    /// <summary>Patches the collab service applied, by suggestion id, with their mode (C4 <c>document_applied_changes</c>).</summary>
    public Dictionary<Guid, string> AppliedChanges { get; } = [];

    public InMemoryDocumentRepository? Documents { get; set; }
    public InMemorySourceRepository? Sources { get; set; }
    public InMemoryProjectRepository? Projects { get; set; }

    /// <summary>When set, deleted workspaces' sections are left out, as the queries' join does.</summary>
    public InMemoryWorkspaceRepository? Workspaces { get; set; }

    /// <summary>When set, sections and sources with an active or recently failed job are left out, as the queries do.</summary>
    public InMemoryJobRepository? Jobs { get; set; }

    public int SaveCount { get; set; }

    internal bool InLiveDocument(LiveSection section)
    {
        var document = Documents?.Documents.FirstOrDefault(d => d.Id == section.DocumentId);
        var project = document is null ? null : Projects?.Projects.FirstOrDefault(p => p.Id == document.ProjectId);
        var deleted = Workspaces?.Workspaces.FirstOrDefault(w => w.Id == section.WorkspaceId) is { IsDeleted: true };
        return document is { IsTrashed: false } && project is { ArchivedAt: null } && !deleted;
    }

    internal bool Blocked(Arxtic.Domain.Pipeline.JobKind kind, Guid target, DateTime failedSince) =>
        Jobs?.Jobs.Any(j => j.Kind == kind && j.TargetId == target &&
                            (j.Status is Arxtic.Domain.Pipeline.UpdateJobStatus.Queued or Arxtic.Domain.Pipeline.UpdateJobStatus.Running ||
                             (j.Status == Arxtic.Domain.Pipeline.UpdateJobStatus.Failed && j.CompletedAtUtc > failedSince))) == true;
}

public sealed class InMemoryLiveSectionRepository(LiveSectionStore store) : ILiveSectionRepository
{
    public InMemoryLiveSectionRepository() : this(new LiveSectionStore()) { }

    public LiveSectionStore Store { get; } = store;

    public Task<LiveSection?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Sections.FirstOrDefault(s => s.Id == id));

    /// <summary>In memory there's one copy of each section, always the latest.</summary>
    public Task<LiveSection?> GetLatestAsync(Guid id, CancellationToken cancellationToken = default) => GetByIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<LiveSection>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections.Where(s => s.DocumentId == documentId).OrderBy(s => s.CreatedAt).ToList());

    public Task<IReadOnlyList<LiveSection>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections.Where(s => ids.Contains(s.Id)).ToList());

    public Task<IReadOnlyList<LiveSection>> ListActiveAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections.Where(s => s.WorkspaceId == workspaceId && s.IsActive).ToList());

    public Task<int> CountInWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Sections.Count(s => s.WorkspaceId == workspaceId && s.Status != LiveSectionStatus.Detached));

    public Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default) =>
        action(cancellationToken);

    public Task<IReadOnlyList<LiveSection>> ListReadingSourceAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections.Where(s => s.SourceIds().Contains(sourceId)).ToList());

    public Task<IReadOnlyList<LiveSection>> ListReadingSectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections.Where(s => s.UpstreamSectionIds().Contains(sectionId)).ToList());

    public Task<IReadOnlyList<SectionEdge>> ListSectionEdgesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SectionEdge>>(Store.Sections
            .Where(s => s.WorkspaceId == workspaceId)
            .SelectMany(s => s.UpstreamSectionIds(enabledOnly: false).Select(u => new SectionEdge(s.Id, u)))
            .ToList());

    public Task<IReadOnlyList<Guid>> ListSourcesDueForCheckAsync(
        DateTime nowUtc, DateTime failedSinceUtc, int limit, CancellationToken cancellationToken = default)
    {
        var used = Store.Sections.Where(s => s.IsActive && Store.InLiveDocument(s)).SelectMany(s => s.SourceIds()).ToHashSet();
        return Task.FromResult<IReadOnlyList<Guid>>((Store.Sources?.Sources ?? [])
            .Where(s => used.Contains(s.Id) && ((s.NextCheckAt is { } next && next <= nowUtc) ||
                                                (HookPending(s) is { } hook && (s.LastFetchedAtUtc is null || hook > s.LastFetchedAtUtc))))
            .Where(s => !Store.Blocked(Arxtic.Domain.Pipeline.JobKind.CheckSource, s.Id, failedSinceUtc))
            .OrderBy(s => s.NextCheckAt ?? DateTime.MinValue)
            .Take(limit)
            .Select(s => s.Id)
            .ToList());
    }

    /// <summary>As stored: the entity's value, or a later one a hook wrote meanwhile.</summary>
    private DateTime? HookPending(Source source) =>
        Store.Sources?.PendingHooks.TryGetValue(source.Id, out var written) == true && (source.HookPendingAt is null || written > source.HookPendingAt)
            ? written
            : source.HookPendingAt;

    public Task<bool> IsSourceReadAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Sections.Any(s => s.IsActive && Store.InLiveDocument(s) && s.SourceIds().Contains(sourceId)));

    public Task<IReadOnlyList<Guid>> ListDueWorkspacesAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Store.Sections.Where(s => s.IsActive && s.DueAt <= nowUtc).Select(s => s.WorkspaceId).Distinct().ToList());

    public Task<IReadOnlyList<LiveSection>> ListDueAsync(DueQuery query, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSection>>(Store.Sections
            .Where(s => s.IsActive && s.DueAt is { } due && due <= query.NowUtc && Store.InLiveDocument(s))
            .Where(s => !(NeedsModel(s) && (query.AiOff || query.WorkspacesWithoutAi.Contains(s.WorkspaceId))))
            .Where(s => !Store.Blocked(Arxtic.Domain.Pipeline.JobKind.RunSection, s.Id, query.FailedSinceUtc))
            .OrderBy(s => s.DueAt).ThenBy(s => s.Id)
            .Take(limit)
            .ToList());

    private static bool NeedsModel(LiveSection s) =>
        SectionRunPolicy.NeedsModel(s, SectionRunPolicy.DueTrigger(s));

    public Task<IReadOnlyList<Guid>> ListAbandonedAsync(DateTime detachedBefore, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Store.Sections
            .Where(s => s.PlacedAt is null && s.Status == LiveSectionStatus.Detached && s.DetachedAt < detachedBefore)
            .OrderBy(s => s.DetachedAt).Select(s => s.Id).Take(limit).ToList());

    public Task<IReadOnlyList<SectionPlacement>> ListPlacementChangesAsync(
        DateTime placedBefore, DateTime unplacedBefore, int limit, CancellationToken cancellationToken = default)
    {
        var changes = new List<SectionPlacement>();
        foreach (var s in Store.Sections)
        {
            (Projection Projection, DateTime UpdatedAt)? stored =
                Store.Documents?.Projections.TryGetValue(s.DocumentId, out var p) == true ? p : null;
            var inDocument = stored?.Projection.Sections.Any(x => x.SectionId == s.Id) ?? false;
            var detached = s.Status == LiveSectionStatus.Detached;
            var gone = !detached && !inDocument &&
                       ((s.PlacedAt is { } placed && stored?.UpdatedAt > placed && placed < placedBefore) ||
                        (s.PlacedAt is null && s.CreatedAt < unplacedBefore));
            if ((detached && inDocument) || (s.PlacedAt is null && inDocument) || gone)
                changes.Add(new SectionPlacement(s.Id, inDocument));
        }
        return Task.FromResult<IReadOnlyList<SectionPlacement>>(changes.Take(limit).ToList());
    }

    public Task<IReadOnlyDictionary<Guid, DocumentSectionCounts>> CountByDocumentsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, DocumentSectionCounts>();
        foreach (var id in documentIds.Distinct())
        {
            var waiting = Store.Suggestions.Count(s => s.DocumentId == id && s.IsPending);
            var stale = Store.Sections.Count(s => s.DocumentId == id && s.StaleReason != null && s.Status != LiveSectionStatus.Detached);
            if (waiting + stale > 0)
                result[id] = new DocumentSectionCounts(waiting, stale);
        }
        return Task.FromResult<IReadOnlyDictionary<Guid, DocumentSectionCounts>>(result);
    }

    public Task<IReadOnlyList<Guid>> ListDocumentsNeedingReviewAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Store.Suggestions.Where(s => s.WorkspaceId == workspaceId && s.IsPending).Select(s => s.DocumentId)
            .Concat(Store.Sections.Where(s => s.WorkspaceId == workspaceId && s.StaleReason != null && s.Status != LiveSectionStatus.Detached)
                .Select(s => s.DocumentId))
            .Distinct()
            .ToList());

    public Task AddAsync(LiveSection section, CancellationToken cancellationToken = default)
    {
        Store.Sections.Add(section);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(LiveSection section, CancellationToken cancellationToken = default)
    {
        Remove([section.Id]);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var ids = Store.Sections.Where(s => s.DocumentId == documentId).Select(s => s.Id).ToList();
        Store.Suggestions.RemoveAll(s => s.DocumentId == documentId);
        Remove(ids);
        return Task.FromResult<IReadOnlyList<Guid>>(ids);
    }

    public Task<IReadOnlyList<LiveSectionItem>> ListItemsAsync(
        Guid sectionId, SectionItemState? state = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSectionItem>>(Store.Items
            .Where(i => i.SectionId == sectionId && (state is null || i.State == state))
            .OrderBy(i => i.FirstSeenAt).ThenBy(i => i.ItemKey, StringComparer.Ordinal)
            .ToList());

    public Task<int> AddItemsAsync(Guid sectionId, IReadOnlyList<LiveSectionItem> items, CancellationToken cancellationToken = default)
    {
        var added = 0;
        foreach (var item in items.Where(i => i.SectionId == sectionId))
        {
            if (Store.Items.Any(i => i.SectionId == sectionId && i.ItemKey == item.ItemKey))
                continue;
            Store.Items.Add(item);
            added++;
        }
        return Task.FromResult(added);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        Store.SaveCount++;
        return Task.CompletedTask;
    }

    // As the foreign keys do: inputs on a deleted section go, its items go, and its suggestions lose their section.
    private void Remove(IReadOnlyCollection<Guid> ids)
    {
        Store.Sections.RemoveAll(s => ids.Contains(s.Id));
        Store.Items.RemoveAll(i => ids.Contains(i.SectionId));
        RemoveReaders(ids, Store.Sections);
    }

    public Task RemoveReadersElsewhereAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        RemoveReaders(Store.Sections.Where(s => s.DocumentId == documentId).Select(s => s.Id).ToList(), Store.Sections.Where(s => s.DocumentId != documentId));
        return Task.CompletedTask;
    }

    private static void RemoveReaders(IReadOnlyCollection<Guid> ids, IEnumerable<LiveSection> readers)
    {
        foreach (var other in readers)
        {
            var kept = other.Inputs.Where(i => i.Kind != SectionInputKind.Section || !ids.Contains(i.TargetId))
                .Select(i => new SectionInputSpec(i.Kind, i.TargetId, i.Enabled)).ToList();
            if (kept.Count != other.Inputs.Count)
                other.SetInputs(kept, DateTime.UtcNow);
        }
    }
}

public sealed class InMemorySuggestionRepository(LiveSectionStore store) : ISuggestionRepository
{
    public LiveSectionStore Store { get; } = store;

    public Task<Suggestion?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Suggestions.FirstOrDefault(s => s.Id == id));

    public Task<IReadOnlyList<Suggestion>> ListByDocumentAsync(
        Guid documentId, SuggestionStatus? status = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.DocumentId == documentId && (status is null || s.Status == status))
            .OrderByDescending(s => s.CreatedAt)
            .ToList());

    public Task<IReadOnlyList<Suggestion>> ListPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions.Where(s => s.SectionId == sectionId && s.IsPending)
            .OrderBy(s => s.CreatedAt).ToList());

    public Task<int> CountWaitingAsync(Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default) =>
        Task.FromResult(Waiting(workspaceId, hidden).Count());

    public Task<IReadOnlyList<Guid>> ListWaitingDocumentsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Waiting(workspaceId, hidden).Select(s => s.DocumentId).Distinct().ToList());

    public Task<IReadOnlyList<Suggestion>> ListWaitingAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Waiting(workspaceId, hidden).GroupBy(s => s.DocumentId).OrderByDescending(g => g.Max(s => s.CreatedAt))
            .SelectMany(g => g.OrderBy(s => s.CreatedAt)).Take(limit).ToList());

    private IEnumerable<Suggestion> Waiting(Guid workspaceId, IReadOnlyCollection<Guid> hidden) =>
        Store.Suggestions.Where(s => s.WorkspaceId == workspaceId && !hidden.Contains(s.DocumentId) && s.IsPending && s.Blocks.Count > 0);

    public Task<IReadOnlyList<Suggestion>> ListAppliedAsync(
        IReadOnlyCollection<Guid> documentIds, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => documentIds.Contains(s.DocumentId) && s.ResolvedAt >= from && s.ResolvedAt < to
                        && s.Status is SuggestionStatus.Accepted or SuggestionStatus.PartiallyAccepted)
            .OrderByDescending(s => s.ResolvedAt).ToList());

    public Task<ILookup<Guid, SuggestionChange>> ListChangesAsync(IReadOnlyCollection<Guid> suggestionIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.SuggestionChanges.Where(c => suggestionIds.Contains(c.SuggestionId)).ToLookup(c => c.SuggestionId));

    public Task<IReadOnlyList<Suggestion>> ListRejectedAsync(
        Guid documentId, Guid? sectionId, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.DocumentId == documentId && s.SectionId == sectionId && s.AuthorKind != SuggestionAuthorKind.Person &&
                        (sectionId is null || s.AuthorKind == SuggestionAuthorKind.Section) &&
                        s.Status is SuggestionStatus.Rejected or SuggestionStatus.PartiallyAccepted)
            .OrderByDescending(s => s.CreatedAt).Take(limit).ToList());

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListPendingIdsBySectionsAsync(
        IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>>(Store.Suggestions
            .Where(s => s.SectionId is { } id && sectionIds.Contains(id) && s.IsPending)
            .OrderBy(s => s.CreatedAt)
            .GroupBy(s => s.SectionId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(s => s.Id).ToList()));

    public Task<int> CountPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Suggestions.Count(s => s.SectionId == sectionId && s.IsPending));

    public Task<IReadOnlyList<Suggestion>> ListOrphanedAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.IsPending && Store.Documents?.Projections.TryGetValue(s.DocumentId, out var p) == true &&
                        p.UpdatedAt > s.CreatedAt + margin && p.Projection.Suggestions.All(x => x.Id != s.Id)
                        && (s.AuthorKind != SuggestionAuthorKind.Person || s.Edits.Count > 0))
            .Take(limit)
            .ToList());

    public Task<IReadOnlyList<Suggestion>> ListUnsettledAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.IsPending && s.AuthorKind is SuggestionAuthorKind.Assistant or SuggestionAuthorKind.Agent && s.Blocks.Count == 0 &&
                        Store.Documents?.Projections.TryGetValue(s.DocumentId, out var p) == true &&
                        p.UpdatedAt > s.CreatedAt + margin && p.Projection.Suggestions.Any(x => x.Id == s.Id))
            .Take(limit)
            .ToList());

    public Task<Suggestion?> FindOpenForPersonAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.Suggestions.Where(s => s.DocumentId == documentId && s.IsOpenFor(userId))
            .OrderByDescending(s => s.CreatedAt).FirstOrDefault());

    public Task<IReadOnlyList<Suggestion>> ListPendingForPeopleInChangedDocumentsAsync(
        DateTime changedAfter, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.IsPending && s.AuthorKind == SuggestionAuthorKind.Person
                        && Store.Documents?.Projections.TryGetValue(s.DocumentId, out var p) == true && p.UpdatedAt > changedAfter)
            .OrderBy(s => s.CreatedAt).Take(limit).ToList());

    public Task<IReadOnlyList<Suggestion>> ListEmptyForPeopleAsync(DateTime createdBefore, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Suggestion>>(Store.Suggestions
            .Where(s => s.IsPending && s.AuthorKind == SuggestionAuthorKind.Person && s.CreatedAt < createdBefore && s.Edits.Count == 0)
            .OrderBy(s => s.CreatedAt).Take(limit).ToList());

    public Task<string?> AppliedModeAsync(Guid documentId, Guid suggestionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Store.AppliedChanges.TryGetValue(suggestionId, out var mode) ? mode : null);

    /// <summary>The next save fails as if another writer changed a suggestion first (its <c>xmin</c>).</summary>
    public bool ConflictOnNextSave { get; set; }

    public Task AddAsync(Suggestion suggestion, CancellationToken cancellationToken = default)
    {
        Store.Suggestions.Add(suggestion);
        return Task.CompletedTask;
    }

    public void Remove(Suggestion suggestion) => Store.Suggestions.Remove(suggestion);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (ConflictOnNextSave)
        {
            ConflictOnNextSave = false;
            throw new Arxtic.Application.Common.ConflictException("The live section changed while this was handled. Try again.");
        }
        Store.SaveCount++;
        return Task.CompletedTask;
    }
}

public sealed class InMemorySectionRunRepository : ISectionRunRepository
{
    public List<SectionRun> Runs { get; } = [];

    public Task<SectionRun?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Runs.FirstOrDefault(r => r.Id == id));

    public Task<SectionRun?> GetLatestByJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Runs.Where(r => r.JobId == jobId).OrderByDescending(r => r.StartedAt).ThenByDescending(r => Runs.IndexOf(r)).FirstOrDefault());

    public Task<IReadOnlyList<SectionRun>> ListBySectionAsync(Guid sectionId, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SectionRun>>(Runs.Where(r => r.SectionId == sectionId)
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => Runs.IndexOf(r)).Take(limit).ToList());

    public Task AddAsync(SectionRun run, CancellationToken cancellationToken = default)
    {
        Runs.Add(run);
        return Task.CompletedTask;
    }

    public void Remove(SectionRun run) => Runs.Remove(run);

    public Task<int> PruneAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
    {
        var old = Runs.Where(r => r.CompletedAt is not null && r.StartedAt < startedBeforeUtc &&
                                  Runs.Any(n => n.SectionId == r.SectionId && n.StartedAt > r.StartedAt)).ToList();
        Runs.RemoveAll(old.Contains);
        return Task.FromResult(old.Count);
    }

    public Task DeleteBySectionsAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        Runs.RemoveAll(r => sectionIds.Contains(r.SectionId));
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Deletion ledgers in memory (C25.3), written at once as the repository writes them.</summary>
public sealed class InMemorySectionDeletionLedgerRepository : ISectionDeletionLedgerRepository
{
    public Dictionary<Guid, SectionDeletionLedger> Ledgers { get; } = [];

    /// <summary>Every reset, in order.</summary>
    public List<Guid> Resets { get; } = [];

    public Task<SectionDeletionLedger?> GetAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Ledgers.GetValueOrDefault(sectionId));

    public Task StartAsync(Guid sectionId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        Ledgers[sectionId] = new SectionDeletionLedger(sectionId, baselineWords, deletedWords, now);
        return Task.CompletedTask;
    }

    public Task AddDeletedAsync(Guid sectionId, int removedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        if (removedWords > 0 && Ledgers.TryGetValue(sectionId, out var ledger))
            Ledgers[sectionId] = new SectionDeletionLedger(sectionId, ledger.BaselineWords, ledger.DeletedWords + removedWords, ledger.Since);
        return Task.CompletedTask;
    }

    public Task ResetAsync(IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        foreach (var id in sectionIds)
        {
            Ledgers.Remove(id);
            Resets.Add(id);
        }
        return Task.CompletedTask;
    }
}

/// <summary>Documents' deletion ledgers in memory (document scope, C26.3), written at once as the repository writes them.</summary>
public sealed class InMemoryDocumentDeletionLedgerRepository : IDocumentDeletionLedgerRepository
{
    public Dictionary<Guid, DocumentDeletionLedger> Ledgers { get; } = [];

    /// <summary>Every reset, in order.</summary>
    public List<Guid> Resets { get; } = [];

    public Task<DocumentDeletionLedger?> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Ledgers.GetValueOrDefault(documentId));

    public Task StartAsync(Guid documentId, int baselineWords, int deletedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        Ledgers[documentId] = new DocumentDeletionLedger(documentId, baselineWords, deletedWords, now);
        return Task.CompletedTask;
    }

    public Task AddDeletedAsync(Guid documentId, int removedWords, DateTime now, CancellationToken cancellationToken = default)
    {
        if (removedWords > 0 && Ledgers.TryGetValue(documentId, out var ledger))
            Ledgers[documentId] = new DocumentDeletionLedger(documentId, ledger.BaselineWords, ledger.DeletedWords + removedWords, ledger.Since);
        return Task.CompletedTask;
    }

    public Task ResetAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Ledgers.Remove(documentId);
        Resets.Add(documentId);
        return Task.CompletedTask;
    }
}

/// <summary>Jobs in memory, with the repository's rule: one queued or running job per kind and target.</summary>
public sealed class InMemoryJobRepository : IUpdateJobRepository
{
    public List<UpdateJob> Jobs { get; } = [];
    public Action? BeforeEnqueue { get; set; }

    public Task<UpdateJob?> ClaimNextJobAsync(string lockId, JobLane lane, CancellationToken cancellationToken = default)
    {
        var job = Jobs.Where(j => JobLanes.ArchiveKinds.Contains(j.Kind) == (lane == JobLane.Archive) && j.Status == UpdateJobStatus.Queued && j.AttemptCount < j.MaxAttempts && j.ScheduledFor <= DateTime.UtcNow)
            .OrderBy(j => j.CreatedAtUtc).FirstOrDefault();
        job?.Claim(lockId);
        return Task.FromResult(job);
    }

    public Task<UpdateJob> EnqueueAsync(UpdateJob job, CancellationToken cancellationToken = default, bool merge = true)
    {
        BeforeEnqueue?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var existing = Active(job.Kind, job.TargetId);
        if (existing is not null)
        {
            if (merge)
                existing.MergeRequest(job.Trigger, job.ScheduledFor, job.RequestedByUserId);
            return Task.FromResult(existing);
        }
        Jobs.Add(job);
        return Task.FromResult(job);
    }

    public Task<UpdateJob?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Jobs.FirstOrDefault(j => j.Id == id));

    public Task<UpdateJob?> GetActiveAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Active(kind, targetId));

    public Task<UpdateJob?> GetLatestAsync(JobKind kind, Guid targetId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Jobs.Where(j => j.Kind == kind && j.TargetId == targetId).OrderByDescending(j => j.CreatedAtUtc)
            .ThenByDescending(j => Jobs.IndexOf(j)).FirstOrDefault());

    public Task<IReadOnlyList<UpdateJob>> ListStuckRunningAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<UpdateJob>>(Jobs.Where(j => j.Status == UpdateJobStatus.Running && j.StartedAtUtc < startedBeforeUtc).ToList());

    public Task DeleteByTargetAsync(Guid targetId, CancellationToken cancellationToken = default)
    {
        Jobs.RemoveAll(j => j.TargetId == targetId);
        return Task.CompletedTask;
    }

    public Task<int> PruneFinishedAsync(DateTime createdBeforeUtc, CancellationToken cancellationToken = default)
    {
        var old = Jobs.Where(j => j.IsFinished && j.CreatedAtUtc < createdBeforeUtc &&
                                  Jobs.Any(k => k.Kind == j.Kind && k.TargetId == j.TargetId && k.CreatedAtUtc > j.CreatedAtUtc)).ToList();
        Jobs.RemoveAll(old.Contains);
        return Task.FromResult(old.Count);
    }

    public Task<IReadOnlyList<JobQueueCount>> CountQueueAsync(DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<JobQueueCount>>(Jobs
            .Where(j => j.Status is UpdateJobStatus.Queued or UpdateJobStatus.Running)
            .GroupBy(j => j.Kind)
            .Select(g =>
            {
                var due = g.Where(j => j.Status == UpdateJobStatus.Queued && j.AttemptCount < j.MaxAttempts && j.ScheduledFor <= nowUtc).ToList();
                return new JobQueueCount(g.Key, due.Count, g.Count(j => j.Status == UpdateJobStatus.Queued && j.ScheduledFor > nowUtc),
                    g.Count(j => j.Status == UpdateJobStatus.Running), due.Count == 0 ? null : due.Min(j => j.ScheduledFor));
            })
            .ToList());

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public IReadOnlyList<UpdateJob> Of(JobKind kind, Guid targetId) => Jobs.Where(j => j.Kind == kind && j.TargetId == targetId).ToList();

    private UpdateJob? Active(JobKind kind, Guid targetId) =>
        Jobs.FirstOrDefault(j => j.Kind == kind && j.TargetId == targetId && j.Status is UpdateJobStatus.Queued or UpdateJobStatus.Running);
}

public static class LiveSectionsFakes
{
    /// <summary>
    /// Registers the live section repositories in memory, for API tests without a database (the documents routes
    /// read live section counts).
    /// </summary>
    public static LiveSectionStore AddInMemoryLiveSections(
        this IServiceCollection services, LiveSectionStore? store = null, InMemoryJobRepository? jobs = null,
        InMemorySectionRunRepository? runs = null, InMemoryNotificationRepository? notifications = null,
        InMemorySectionDeletionLedgerRepository? ledgers = null, InMemoryDocumentDeletionLedgerRepository? documentLedgers = null)
    {
        store ??= new LiveSectionStore();
        services.AddSingleton<ISectionDeletionLedgerRepository>(ledgers ?? new InMemorySectionDeletionLedgerRepository());
        services.AddSingleton<IDocumentDeletionLedgerRepository>(documentLedgers ?? new InMemoryDocumentDeletionLedgerRepository());
        services.AddSingleton<ILiveSectionRepository>(new InMemoryLiveSectionRepository(store));
        services.AddSingleton<ISuggestionRepository>(new InMemorySuggestionRepository(store));
        services.AddSingleton<IUpdateJobRepository>(jobs ?? new InMemoryJobRepository());
        services.AddSingleton<ISectionRunRepository>(runs ?? new InMemorySectionRunRepository());
        services.AddSingleton<INotificationRepository>(notifications ?? new InMemoryNotificationRepository());
        services.AddSingleton<INotificationPush>(new NoPush());
        services.AddSingleton<IChannels>(new RecordingChannels());
        // A permanent document delete takes its comment threads along (C19.4).
        services.AddSingleton<Arxtic.Domain.Collaboration.ICommentRepository>(new InMemoryCommentRepository());
        services.AddSingleton<Arxtic.Domain.Collaboration.IDocumentMentionRepository>(new InMemoryDocumentMentionRepository());
        services.AddSingleton<IWorkspaceTemplateRepository>(store.WorkspaceTemplates);
        // Every document view reads its review (C12.2); the reminder scan skips trashed documents.
        services.AddSingleton<Arxtic.Domain.Documents.IDocumentReviewRepository>(provider => new InMemoryDocumentReviewRepository
        {
            Documents = provider.GetService<Arxtic.Domain.Documents.IDocumentRepository>() as InMemoryDocumentRepository,
        });
        // A copy of a document keeps the live values it had (C42.8).
        services.AddSingleton<Arxtic.Domain.Documents.ISectionEmbedRepository>(provider => new InMemorySectionEmbedRepository(
            provider.GetService<Arxtic.Domain.Documents.IDocumentRepository>() as InMemoryDocumentRepository ?? new InMemoryDocumentRepository(), store));
        return store;
    }
}

/// <summary>A workspace's own templates (C14.1), in memory.</summary>
public sealed class InMemoryWorkspaceTemplateRepository : IWorkspaceTemplateRepository
{
    public List<WorkspaceTemplate> Templates { get; } = [];

    public Task<IReadOnlyList<WorkspaceTemplateSummary>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WorkspaceTemplateSummary>>(Templates.Where(t => t.WorkspaceId == workspaceId)
            .OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id)
            .Select(t => new WorkspaceTemplateSummary(t.Id, t.Name, t.Description, t.Sections, t.CreatedByUserId, t.CreatedAt, t.UpdatedAt))
            .ToList());

    public Task<WorkspaceTemplate?> GetAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Templates.FirstOrDefault(t => t.WorkspaceId == workspaceId && t.Id == id));

    public Task<int> CountAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Templates.Count(t => t.WorkspaceId == workspaceId));

    public Task AddAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default)
    {
        Templates.Add(template);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default)
    {
        Templates.Remove(template);
        return Task.CompletedTask;
    }

    public Task<int> DeleteByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Templates.RemoveAll(t => t.WorkspaceId == workspaceId));

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Model calls counted in memory.</summary>
public sealed class InMemoryModelCallCounter : IModelCallCounter
{
    public Dictionary<(Guid WorkspaceId, ModelCaller Caller, DateOnly Day), int> Calls { get; } = [];

    public Task<int> CountAsync(Guid workspaceId, ModelCaller caller, DateOnly day, CancellationToken cancellationToken)
    {
        lock (Calls)
            return Task.FromResult(Calls.GetValueOrDefault((workspaceId, caller, day)));
    }

    public Task AddAsync(Guid workspaceId, ModelCaller caller, DateOnly day, CancellationToken cancellationToken) =>
        TryAddAsync(workspaceId, caller, day, null, cancellationToken);

    public Task<bool> TryAddAsync(Guid workspaceId, ModelCaller caller, DateOnly day, int? cap, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            var count = Calls.GetValueOrDefault((workspaceId, caller, day));
            if (count >= cap)
                return Task.FromResult(false);
            Calls[(workspaceId, caller, day)] = count + 1;
            return Task.FromResult(true);
        }
    }
}

/// <summary>A usage meter in memory: holds <c>res_1</c>, <c>res_2</c> and so on, and what became of them.</summary>
public sealed class RecordingUsageMeter : IUsageMeter
{
    public sealed record Request(string HoldId, string WorkspaceId, string AccountSub, string Meter, decimal Quantity, string Operation);

    public List<Request> Reserved { get; } = [];

    /// <summary>What was charged, by the operation it was held for.</summary>
    public List<(string? Operation, decimal Quantity)> Committed { get; } = [];

    /// <summary>The holds given back.</summary>
    public List<string> Released { get; } = [];

    /// <summary>The holds that were kept longer.</summary>
    public List<string> Extended { get; } = [];

    /// <summary>Refuses every hold, as Accounts does for a workspace with nothing left.</summary>
    public bool Refuse { get; set; }
    public Action? OnReserve { get; set; }

    public Task<UsageHold> ReserveAsync(string workspaceId, string accountSub, string meter, decimal quantity, string operation, CancellationToken ct)
    {
        OnReserve?.Invoke();
        if (Refuse)
            throw new UsageLimitException("There is no usage left.", new Dictionary<string, string>());
        lock (Reserved)
        {
            var id = $"res_{Reserved.Count + 1}";
            Reserved.Add(new(id, workspaceId, accountSub, meter, quantity, operation));
            return Task.FromResult(new UsageHold(this, id, DateTimeOffset.UtcNow.AddMinutes(15)));
        }
    }

    public Task<bool> CommitAsync(string holdId, decimal quantity)
    {
        lock (Reserved)
            Committed.Add((Reserved.Find(r => r.HoldId == holdId)?.Operation, quantity));
        return Task.FromResult(true);
    }

    public Task ReleaseAsync(string holdId)
    {
        lock (Reserved)
            Released.Add(holdId);
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> ExtendAsync(string holdId, int minutes, CancellationToken ct)
    {
        lock (Reserved)
            Extended.Add(holdId);
        return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow.AddMinutes(minutes));
    }
}

/// <summary>A source checker that answers with scripted results, in order (the last one repeats).</summary>
public sealed class ScriptedSourceChecker : Arxtic.Application.Sources.ISourceChecker
{
    private readonly Queue<Func<Guid, Arxtic.Application.Sources.SourceCheckResult>> _results = new();

    public List<(Guid SourceId, Arxtic.Application.Sources.SourceCheckReason Reason)> Checks { get; } = [];

    public ScriptedSourceChecker Returns(Func<Guid, Arxtic.Application.Sources.SourceCheckResult> result)
    {
        _results.Enqueue(result);
        return this;
    }

    /// <summary>Forgets what was scripted: every check answers <paramref name="result"/> from now on.</summary>
    public ScriptedSourceChecker Always(Func<Guid, Arxtic.Application.Sources.SourceCheckResult> result)
    {
        _results.Clear();
        return Returns(result);
    }

    public Task<Arxtic.Application.Sources.SourceCheckResult> CheckAsync(
        Guid sourceId, Arxtic.Application.Sources.SourceCheckReason reason, CancellationToken ct = default)
    {
        Checks.Add((sourceId, reason));
        var next = _results.Count > 1 ? _results.Dequeue() : _results.Peek();
        return Task.FromResult(next(sourceId));
    }
}

public sealed class NoPush : INotificationPush
{
    public Task ShowAsync(IReadOnlyList<Notification> notifications, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class InMemoryNotificationRepository : INotificationRepository
{
    private readonly List<Notification> _added = [];

    public List<Notification> Notifications { get; } = [];

    /// <summary>
    /// Another writer's notification, saved just before the next save: when that save adds one of the same person,
    /// kind and subject, it fails as the database's unique index makes it (the new ones discarded, then
    /// <see cref="DuplicateNotificationException"/>), and the other writer's is stored.
    /// </summary>
    public Notification? SavedConcurrently { get; set; }

    /// <summary>How many saves met <see cref="SavedConcurrently"/>.</summary>
    public int Duplicates { get; private set; }

    public Task<ListPage<Notification>> ListAsync(
        Guid userId, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
        Task.FromResult(Notifications
            .Where(n => n.UserId == userId && (!filter.Unread || n.ReadAt is null) && (filter.Kinds is null || filter.Kinds.Contains(n.Kind)))
            .Where(n => filter.Since is null || n.CreatedAt > filter.Since)
            .Where(n => filter.Until is null || n.CreatedAt <= filter.Until)
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Page(n => n.Id, cursor, limit));

    public Task<IReadOnlyDictionary<Guid, DateTime>> ListUnreadPeopleAsync(
        IReadOnlyCollection<NotificationKind> kinds, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DateTime>>(Notifications
            .Where(n => n.ReadAt is null && kinds.Contains(n.Kind) && n.CreatedAt > from && n.CreatedAt <= to)
            .GroupBy(n => n.UserId).ToDictionary(own => own.Key, own => own.Max(n => n.CreatedAt)));

    public Task MarkReadAsync(Guid userId, IReadOnlyCollection<Guid>? ids, DateTime now, CancellationToken cancellationToken = default)
    {
        foreach (var notification in Notifications.Where(n => n.UserId == userId && ids?.Contains(n.Id) != false))
            notification.MarkRead(now);
        return Task.CompletedTask;
    }

    public Task<Notification?> FindUnreadAsync(Guid userId, NotificationKind kind, NotificationSubject subject, CancellationToken cancellationToken = default) =>
        Task.FromResult(Notifications.FirstOrDefault(n => n.UserId == userId && n.Kind == kind && n.ReadAt is null && n.Subject == subject));

    public Task DeleteByThreadAsync(Guid threadId, CancellationToken cancellationToken = default)
    {
        Notifications.RemoveAll(n => n.ThreadId == threadId);
        return Task.CompletedTask;
    }

    public Task MarkReadAsync(
        NotificationSubject subject, IReadOnlyCollection<NotificationKind> kinds, DateTime now, CancellationToken cancellationToken = default)
    {
        foreach (var notification in Notifications.Where(n => n.Subject == subject && kinds.Contains(n.Kind)))
            notification.MarkRead(now);
        return Task.CompletedTask;
    }

    public Task AddAsync(Notification notification, CancellationToken cancellationToken = default)
    {
        Notifications.Add(notification);
        _added.Add(notification);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (SavedConcurrently is { } other
            && _added.Any(n => n.UserId == other.UserId && n.Kind == other.Kind && n.Subject == other.Subject))
        {
            foreach (var added in _added)
                Notifications.Remove(added);
            _added.Clear();
            Notifications.Add(other);
            SavedConcurrently = null;
            Duplicates++;
            throw new DuplicateNotificationException();
        }
        _added.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>
/// An AI client that answers JSON requests from a script, in order (the last answer repeats), and records every
/// request. Each answer reports 1,000 prompt and 200 output tokens, as the e2e stub model does.
/// </summary>
public sealed class ScriptedAiClient : IAiClient
{
    private readonly Queue<Func<AiRequest, object>> _answers = new();
    private Func<AiRequest, object>? _last;

    public List<AiRequest> Requests { get; } = [];
    public static readonly AiUsage Usage = new(1000, 0, 200);

    /// <summary>Answers with this JSON (an object serialized, or a string of JSON), or throws an exception given here.</summary>
    public ScriptedAiClient Then(Func<AiRequest, object> answer)
    {
        _answers.Enqueue(answer);
        return this;
    }

    public ScriptedAiClient Then(object answer) => Then(_ => answer);

    public int SectionCalls => Requests.Count(r => r.Name == Arxtic.Application.Ai.Sections.BlockPatchSchema.Name);

    public Task<AiAnswer> AskAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        if (_answers.TryDequeue(out var next))
            _last = next;
        var answer = (_last ?? throw new InvalidOperationException("The script has no answer for this request."))(request);
        if (answer is Exception failure)
            throw failure;
        var raw = answer as string ?? System.Text.Json.JsonSerializer.Serialize(answer);
        return Task.FromResult(new AiAnswer(System.Text.Json.JsonDocument.Parse(raw).RootElement.Clone(), Usage));
    }
}

public static class TestJobs
{
    /// <summary>Makes a queued job due now, as time passing would (whatever retry or postponement it waits out).</summary>
    public static void MakeDue(UpdateJob job) =>
        typeof(UpdateJob).GetProperty(nameof(UpdateJob.ScheduledFor))!.SetValue(job, DateTime.UtcNow.AddSeconds(-1));
}
