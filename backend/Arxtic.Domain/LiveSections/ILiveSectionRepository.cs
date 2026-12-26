namespace Arxtic.Domain.LiveSections;

/// <summary>An upstream dependency: <see cref="SectionId"/> reads <see cref="UpstreamSectionId"/>.</summary>
public sealed record SectionEdge(Guid SectionId, Guid UpstreamSectionId);

/// <summary>Whether a section's node is in its document's stored projection.</summary>
public sealed record SectionPlacement(Guid SectionId, bool InDocument);

/// <summary>
/// Which due sections <see cref="ILiveSectionRepository.ListDueAsync"/> returns: due at <see cref="NowUtc"/>, leaving
/// out those whose run needs the model while AI is off (<see cref="AiOff"/>) or their workspace can't call it now
/// (<see cref="WorkspacesWithoutAi"/>: no <c>ai</c> in its plan, or its daily cap reached), those with a run queued or
/// running, and those whose last run job failed after <see cref="FailedSinceUtc"/>.
/// </summary>
public sealed record DueQuery(DateTime NowUtc, bool AiOff, IReadOnlyCollection<Guid> WorkspacesWithoutAi, DateTime FailedSinceUtc);

/// <summary>What a document list shows about a document's live sections.</summary>
public sealed record DocumentSectionCounts(int ChangesWaiting, int StaleSections);

public interface ILiveSectionRepository
{
    /// <summary>The section with its inputs, tracked for changes.</summary>
    Task<LiveSection?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The section with its inputs as stored now: what this unit of work tracked of it (changed or not) is forgotten
    /// first, so a request that read it earlier sees what runs, checks and sweeps wrote since. Null when it's gone.
    /// </summary>
    Task<LiveSection?> GetLatestAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The document's sections with their inputs, oldest first.</summary>
    Task<IReadOnlyList<LiveSection>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LiveSection>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>The workspace's Active sections with their inputs.</summary>
    Task<IReadOnlyList<LiveSection>> ListActiveAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>Sections of the workspace that count towards the <c>live_sections</c> limit: all but detached ones.</summary>
    Task<int> CountInWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="action"/> in a transaction holding a lock on the workspace's sections, so two creations
    /// can't both pass the limit.
    /// </summary>
    Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default);

    /// <summary>Sections with an enabled input on the source, whatever their status.</summary>
    Task<IReadOnlyList<LiveSection>> ListReadingSourceAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>Sections with an enabled input on the upstream section (its dependents), whatever their status.</summary>
    Task<IReadOnlyList<LiveSection>> ListReadingSectionAsync(Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>Every upstream dependency between the workspace's sections, enabled or not.</summary>
    Task<IReadOnlyList<SectionEdge>> ListSectionEdgesAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sources due for a check (<c>next_check_at</c> passed, or a hook asked for one after the last check started:
    /// <c>HookPendingAt</c>) that an Active section reads, with an enabled input, in a document outside the trash in a
    /// project that isn't archived of a workspace that isn't deleted; not those whose check is queued or running, or
    /// whose check job failed after <paramref name="failedSinceUtc"/>. The most overdue first.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListSourcesDueForCheckAsync(
        DateTime nowUtc, DateTime failedSinceUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether an Active section reads the source, by the same rule as <see cref="ListSourcesDueForCheckAsync"/>:
    /// a hook asks for a check only then (CONTRACTS C32 rule 1).
    /// </summary>
    Task<bool> IsSourceReadAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>Workspaces (not deleted) with an Active section due at <paramref name="nowUtc"/>.</summary>
    Task<IReadOnlyList<Guid>> ListDueWorkspacesAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Active sections due to run (<see cref="LiveSection.DueAt"/> passed) in a document outside the trash, in a
    /// project that isn't archived, of a workspace that isn't deleted, as <paramref name="query"/> narrows them; the
    /// longest due first. Every section returned can be queued.
    /// </summary>
    Task<IReadOnlyList<LiveSection>> ListDueAsync(DueQuery query, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sections whose status disagrees with their document's stored projection: one that isn't detached but whose
    /// node is gone (a placed one, placed before <paramref name="placedBefore"/>, missing from a projection stored
    /// after its placement; one never placed, created before <paramref name="unplacedBefore"/>), one that is detached
    /// but whose node is back, and one that wasn't placed yet whose node has arrived.
    /// </summary>
    Task<IReadOnlyList<SectionPlacement>> ListPlacementChangesAsync(
        DateTime placedBefore, DateTime unplacedBefore, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sections whose node never arrived and that were detached before <paramref name="detachedBefore"/>: nothing in a
    /// document refers to them.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListAbandonedAsync(DateTime detachedBefore, int limit, CancellationToken cancellationToken = default);

    /// <summary>Pending suggestions and stale sections per document, for the documents that have any.</summary>
    Task<IReadOnlyDictionary<Guid, DocumentSectionCounts>> CountByDocumentsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default);

    /// <summary>Documents of the workspace with a pending suggestion or a stale section.</summary>
    Task<IReadOnlyList<Guid>> ListDocumentsNeedingReviewAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task AddAsync(LiveSection section, CancellationToken cancellationToken = default);

    /// <summary>Removes the document's sections from the inputs of other documents' sections (CONTRACTS C16.9), at once.</summary>
    Task RemoveReadersElsewhereAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>Removes the section, its inputs and items, and other sections' inputs on it. Takes effect on save.</summary>
    Task DeleteAsync(LiveSection section, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the document's sections (with their inputs and items, and other sections' inputs on them) and its
    /// suggestions at once. Returns the ids of the deleted sections.
    /// </summary>
    Task<IReadOnlyList<Guid>> DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>The section's Add new items entries, optionally only those in one state.</summary>
    Task<IReadOnlyList<LiveSectionItem>> ListItemsAsync(
        Guid sectionId, SectionItemState? state = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the items whose keys the section doesn't know yet, at once (not on save), ignoring a key another writer
    /// added meanwhile; returns how many were added.
    /// </summary>
    Task<int> AddItemsAsync(Guid sectionId, IReadOnlyList<LiveSectionItem> items, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// What a pending suggestion does to one block (CONTRACTS C5 <c>changes</c>): <see cref="Op"/> is <c>insert</c>,
/// <c>delete</c> or <c>change</c>, and <see cref="Words"/> the text that is <c>equal</c>, goes (<c>delete</c>) or comes in
/// (<c>insert</c>).
/// </summary>
public sealed record SuggestionChange(Guid SuggestionId, string Block, string Type, string Op, IReadOnlyList<WordChange> Words);

public sealed record WordChange(string Op, string Text);

public interface ISuggestionRepository
{
    /// <summary>The suggestion with its edits, tracked for changes.</summary>
    Task<Suggestion?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The document's suggestions with their edits, newest first, optionally only one status.</summary>
    Task<IReadOnlyList<Suggestion>> ListByDocumentAsync(
        Guid documentId, SuggestionStatus? status = null, CancellationToken cancellationToken = default);

    /// <summary>The section's pending suggestions with their edits, oldest first.</summary>
    Task<IReadOnlyList<Suggestion>> ListPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many suggestions wait for someone in the workspace's documents: outside the trash and archived projects, and
    /// only those the document holds.
    /// </summary>
    Task<int> CountWaitingAsync(Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default);

    /// <summary>The documents <see cref="CountWaitingAsync"/> counts the suggestions of.</summary>
    Task<IReadOnlyList<Guid>> ListWaitingDocumentsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same suggestions with their edits, at most <paramref name="limit"/>: by document, the one with the newest
    /// suggestion first, and oldest first within each.
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListWaitingAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The suggestions of these documents that went in, all or in part, from <paramref name="from"/> until <paramref name="to"/>,
    /// the newest first and without their edits.
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListAppliedAsync(
        IReadOnlyCollection<Guid> documentIds, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// What pending suggestions change, from their documents' stored projections, in document order. One whose document
    /// hasn't been stored since it was made is left out.
    /// </summary>
    Task<ILookup<Guid, SuggestionChange>> ListChangesAsync(IReadOnlyCollection<Guid> suggestionIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Suggestions people rejected, whole or in part: those of the section's runs, or without a section those agents and the
    /// assistant made outside the document's live sections. The newest, at most <paramref name="limit"/>, with their edits
    /// (not tracked).
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListRejectedAsync(Guid documentId, Guid? sectionId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Ids of the pending suggestions of each section (sections without any are left out).</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListPendingIdsBySectionsAsync(
        IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default);

    Task<int> CountPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pending suggestions whose document's stored projection, written well after the suggestion was made, no longer
    /// lists them: people deleted all of their text. A person's suggestion that never held a block (no edits yet) isn't
    /// one: it waits for its author to type, and is deleted after a day if they never do.
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListOrphanedAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The assistant's and agents' pending suggestions that hold no block yet, though their document's stored projection,
    /// written well after the suggestion was made, lists them: their patch went in, its answer was lost, and the document
    /// couldn't be read to settle them then. Nobody can accept or reject them until their blocks are recorded.
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListUnsettledAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The mode (<c>suggest</c> or <c>direct</c>) in which the collab service applied the patch of
    /// <paramref name="suggestionId"/> (CONTRACTS C4 <c>document_applied_changes</c>), or null when it never did.
    /// </summary>
    Task<string?> AppliedModeAsync(Guid documentId, Guid suggestionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The person's pending suggestion on the document that nothing of has been accepted or rejected yet
    /// (<see cref="Suggestion.IsOpenFor"/>), the newest if several; tracked.
    /// </summary>
    Task<Suggestion?> FindOpenForPersonAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pending people's suggestions in documents whose stored projection changed after <paramref name="changedAfter"/>,
    /// oldest first; at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<Suggestion>> ListPendingForPeopleInChangedDocumentsAsync(
        DateTime changedAfter, int limit, CancellationToken cancellationToken = default);

    /// <summary>Pending people's suggestions made before <paramref name="createdBefore"/> that never held a block (no edits).</summary>
    Task<IReadOnlyList<Suggestion>> ListEmptyForPeopleAsync(DateTime createdBefore, int limit, CancellationToken cancellationToken = default);

    Task AddAsync(Suggestion suggestion, CancellationToken cancellationToken = default);

    /// <summary>Removes a suggestion that never reached the document. Takes effect on save.</summary>
    void Remove(Suggestion suggestion);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
