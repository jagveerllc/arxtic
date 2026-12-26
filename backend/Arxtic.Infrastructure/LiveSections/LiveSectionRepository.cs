using Arxtic.Domain.LiveSections;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Arxtic.Infrastructure.LiveSections;

/// <summary>
/// Live sections in PostgreSQL. The sweeps' queries join tables of other contexts by name, read-only: sources
/// (<c>"Sources"</c>), projects (<c>"Projects"</c>), documents and their projections (<c>documents</c>,
/// <c>document_projections</c>), since one database holds them all.
/// </summary>
public sealed class LiveSectionRepository(LiveSectionsDbContext db) : ILiveSectionRepository
{
    // pg_advisory_xact_lock(int, int): this class id plus a hash of the workspace id.
    private const int WorkspaceSectionsLockClass = 0x4c53_0001;

    public Task<LiveSection?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Sections.Include(s => s.Inputs).FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<LiveSection?> GetLatestAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // The inputs first (a save that met a conflict leaves added and deleted ones tracked), then the section: a query
        // never overwrites what the context already tracks.
        foreach (var input in db.ChangeTracker.Entries<LiveSectionInput>().Where(e => e.Entity.SectionId == id).ToList())
            input.State = EntityState.Detached;
        foreach (var section in db.ChangeTracker.Entries<LiveSection>().Where(e => e.Entity.Id == id).ToList())
            section.State = EntityState.Detached;
        return GetByIdAsync(id, cancellationToken);
    }

    public async Task<IReadOnlyList<LiveSection>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.Sections.Include(s => s.Inputs)
            .Where(s => s.DocumentId == documentId)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LiveSection>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return [];
        var list = ids.Distinct().ToList();
        return await db.Sections.Include(s => s.Inputs).Where(s => list.Contains(s.Id)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LiveSection>> ListActiveAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await db.Sections.Include(s => s.Inputs)
            .Where(s => s.WorkspaceId == workspaceId && s.Status == LiveSectionStatus.Active)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

    public Task<int> CountInWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        db.Sections.CountAsync(s => s.WorkspaceId == workspaceId && s.Status != LiveSectionStatus.Detached, cancellationToken);

    public Task ExecuteLockedAsync(Guid workspaceId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({WorkspaceSectionsLockClass}, {workspaceId.GetHashCode()})", cancellationToken);
            await action(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    public async Task<IReadOnlyList<LiveSection>> ListReadingSourceAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        await db.Sections.Include(s => s.Inputs)
            .Where(s => s.Inputs.Any(i => i.SourceId == sourceId && i.Enabled))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LiveSection>> ListReadingSectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        await db.Sections.Include(s => s.Inputs)
            .Where(s => s.Inputs.Any(i => i.UpstreamSectionId == sectionId && i.Enabled))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SectionEdge>> ListSectionEdgesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await (from input in db.Inputs
               join section in db.Sections on input.SectionId equals section.Id
               where section.WorkspaceId == workspaceId && input.UpstreamSectionId != null
               select new SectionEdge(input.SectionId, input.UpstreamSectionId!.Value))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Whether something reads the source <c>src</c>: an Active section with an enabled input, in a document outside the
    /// trash, or its project's weekly checks (C12.3), in a project that isn't archived, of a workspace that isn't deleted.
    /// Shared by the sweep and hooks (C32 rule 1). No parameters, so it can be spliced into a query's text.
    /// </summary>
    private const string IsRead = """
        (EXISTS (
          SELECT 1
          FROM live_section_inputs AS i
          JOIN live_sections AS s ON s.id = i.section_id
          JOIN documents AS d ON d.id = s.document_id
          JOIN "Projects" AS p ON p."Id" = d.project_id
          JOIN "Workspaces" AS w ON w."Id" = s.workspace_id
          WHERE i.source_id = src."Id" AND i.enabled AND s.status = 'Active'
            AND d.deleted_at IS NULL AND p."ArchivedAt" IS NULL AND w."DeletedAtUtc" IS NULL)
         OR EXISTS (
          SELECT 1
          FROM project_review_settings AS r
          JOIN "Projects" AS p ON p."Id" = r.project_id
          JOIN "Workspaces" AS w ON w."Id" = r.workspace_id
          WHERE r.project_id = src."ProjectId" AND r.weekly_checks AND p."ArchivedAt" IS NULL AND w."DeletedAtUtc" IS NULL))
        """;

    public async Task<IReadOnlyList<Guid>> ListSourcesDueForCheckAsync(
        DateTime nowUtc, DateTime failedSinceUtc, int limit, CancellationToken cancellationToken = default)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var failedSince = DateTime.SpecifyKind(failedSinceUtc, DateTimeKind.Utc);
        // Also due: a source a hook asked to check after its last check started (C32 rule 4). Source.RecordCheck makes
        // it due when the check sees the request; this covers one that arrived after the check last read the source.
        return await db.Database.SqlQuery<Guid>(FormattableStringFactory.Create($$"""
            SELECT src."Id" AS "Value"
            FROM "Sources" AS src
            WHERE ((src."NextCheckAt" IS NOT NULL AND src."NextCheckAt" <= {0})
                   OR (src."HookPendingAt" IS NOT NULL AND (src."LastFetchedAtUtc" IS NULL OR src."HookPendingAt" > src."LastFetchedAtUtc")))
              AND {{IsRead}}
              AND NOT EXISTS (
                SELECT 1 FROM "UpdateJobs" AS j
                WHERE j."Kind" = 'CheckSource' AND j."TargetId" = src."Id"
                  AND (j."Status" IN ('Queued', 'Running') OR (j."Status" = 'Failed' AND j."CompletedAtUtc" > {1})))
            ORDER BY src."NextCheckAt" NULLS FIRST, src."Id"
            LIMIT {2}
            """, now, failedSince, limit)).ToListAsync(cancellationToken);
    }

    public async Task<bool> IsSourceReadAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        (await db.Database.SqlQuery<bool>(FormattableStringFactory.Create($$"""
            SELECT {{IsRead}} AS "Value"
            FROM "Sources" AS src
            WHERE src."Id" = {0}
            """, sourceId)).ToListAsync(cancellationToken)).FirstOrDefault();

    public async Task<IReadOnlyList<Guid>> ListDueWorkspacesAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        return await db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT s.workspace_id AS "Value"
            FROM live_sections AS s
            JOIN "Workspaces" AS w ON w."Id" = s.workspace_id
            WHERE s.due_at IS NOT NULL AND s.due_at <= {now} AND s.status = 'Active' AND w."DeletedAtUtc" IS NULL
            """).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LiveSection>> ListDueAsync(DueQuery query, int limit, CancellationToken cancellationToken = default)
    {
        var now = DateTime.SpecifyKind(query.NowUtc, DateTimeKind.Utc);
        var failedSince = DateTime.SpecifyKind(query.FailedSinceUtc, DateTimeKind.Utc);
        var withoutAi = query.WorkspacesWithoutAi.ToArray();
        // A run needs the model for Keep current, for Add new items with an instruction, and for an Update now
        // (a Watch section's "Suggest an update"); see SectionRunPolicy.NeedsModel.
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT s.id AS "Value"
            FROM live_sections AS s
            JOIN documents AS d ON d.id = s.document_id
            JOIN "Projects" AS p ON p."Id" = d.project_id
            JOIN "Workspaces" AS w ON w."Id" = s.workspace_id
            WHERE s.due_at IS NOT NULL AND s.due_at <= {now} AND s.status = 'Active'
              AND d.deleted_at IS NULL AND p."ArchivedAt" IS NULL AND w."DeletedAtUtc" IS NULL
              AND NOT ((s.mode = 'KeepCurrent' OR (s.mode = 'AddItems' AND s.instruction <> '') OR
                        (s.mode = 'Watch' AND s.inputs_changed_by IS NOT DISTINCT FROM 'Manual'))
                       AND ({query.AiOff} OR s.workspace_id = ANY({withoutAi})))
              AND NOT EXISTS (
                SELECT 1 FROM "UpdateJobs" AS j
                WHERE j."Kind" = 'RunSection' AND j."TargetId" = s.id
                  AND (j."Status" IN ('Queued', 'Running') OR (j."Status" = 'Failed' AND j."CompletedAtUtc" > {failedSince})))
            ORDER BY s.due_at, s.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        // Keep the database's order (uuids sort differently in .NET).
        var position = ids.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var sections = await ListByIdsAsync(ids, cancellationToken);
        return sections.OrderBy(s => position[s.Id]).ToList();
    }

    public async Task<IReadOnlyList<SectionPlacement>> ListPlacementChangesAsync(
        DateTime placedBefore, DateTime unplacedBefore, int limit, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.SpecifyKind(unplacedBefore, DateTimeKind.Utc);
        var settled = DateTime.SpecifyKind(placedBefore, DateTimeKind.Utc);
        return await db.Database.SqlQuery<SectionPlacement>($"""
            SELECT x.id AS "SectionId", x.in_document AS "InDocument"
            FROM (
              SELECT s.id, s.status, s.placed_at, s.created_at, p.updated_at AS projected_at,
                     COALESCE(s.id = ANY(p.section_ids), false) AS in_document
              FROM live_sections AS s
              LEFT JOIN document_projections AS p ON p.document_id = s.document_id) AS x
            WHERE (x.status = 'Detached' AND x.in_document)
               OR (x.placed_at IS NULL AND x.in_document)
               OR (x.status <> 'Detached' AND NOT x.in_document
                   AND ((x.placed_at IS NOT NULL AND x.projected_at > x.placed_at AND x.placed_at < {settled})
                        OR (x.placed_at IS NULL AND x.created_at < {cutoff})))
            ORDER BY x.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> ListAbandonedAsync(DateTime detachedBefore, int limit, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.SpecifyKind(detachedBefore, DateTimeKind.Utc);
        return await db.Sections
            .Where(s => s.PlacedAt == null && s.Status == LiveSectionStatus.Detached && s.DetachedAt < cutoff)
            .OrderBy(s => s.DetachedAt).ThenBy(s => s.Id)
            .Select(s => s.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, DocumentSectionCounts>> CountByDocumentsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
            return new Dictionary<Guid, DocumentSectionCounts>();
        var ids = documentIds.Distinct().ToList();
        var waiting = await db.Suggestions
            .Where(s => ids.Contains(s.DocumentId) && s.Status == SuggestionStatus.Pending)
            .GroupBy(s => s.DocumentId)
            .Select(g => new { DocumentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.DocumentId, g => g.Count, cancellationToken);
        var stale = await db.Sections
            .Where(s => ids.Contains(s.DocumentId) && s.StaleReason != null && s.Status != LiveSectionStatus.Detached)
            .GroupBy(s => s.DocumentId)
            .Select(g => new { DocumentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.DocumentId, g => g.Count, cancellationToken);
        return waiting.Keys.Union(stale.Keys).ToDictionary(
            id => id,
            id => new DocumentSectionCounts(waiting.GetValueOrDefault(id), stale.GetValueOrDefault(id)));
    }

    public async Task<IReadOnlyList<Guid>> ListDocumentsNeedingReviewAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        var waiting = db.Suggestions
            .Where(s => s.WorkspaceId == workspaceId && s.Status == SuggestionStatus.Pending)
            .Select(s => s.DocumentId);
        var stale = db.Sections
            .Where(s => s.WorkspaceId == workspaceId && s.StaleReason != null && s.Status != LiveSectionStatus.Detached)
            .Select(s => s.DocumentId);
        return await waiting.Union(stale).ToListAsync(cancellationToken);
    }

    public async Task AddAsync(LiveSection section, CancellationToken cancellationToken = default) =>
        await db.Sections.AddAsync(section, cancellationToken);

    public Task DeleteAsync(LiveSection section, CancellationToken cancellationToken = default)
    {
        // Inputs, items and other sections' inputs on it go through the foreign keys; suggestions keep a null section.
        db.Sections.Remove(section);
        return Task.CompletedTask;
    }

    public Task RemoveReadersElsewhereAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        db.Inputs
            .Where(i => db.Sections.Any(s => s.Id == i.UpstreamSectionId && s.DocumentId == documentId)
                        && db.Sections.Any(s => s.Id == i.SectionId && s.DocumentId != documentId))
            .ExecuteDeleteAsync(cancellationToken);

    public async Task<IReadOnlyList<Guid>> DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var ids = await db.Sections.Where(s => s.DocumentId == documentId).Select(s => s.Id).ToListAsync(cancellationToken);
        await db.Notifications.Where(n => n.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
        await db.Suggestions.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
        await db.Sections.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
        return ids;
    }

    public async Task<IReadOnlyList<LiveSectionItem>> ListItemsAsync(
        Guid sectionId, SectionItemState? state = null, CancellationToken cancellationToken = default)
    {
        var items = db.Items.Where(i => i.SectionId == sectionId);
        if (state is { } wanted)
            items = items.Where(i => i.State == wanted);
        return await items.OrderBy(i => i.FirstSeenAt).ThenBy(i => i.ItemKey).ToListAsync(cancellationToken);
    }

    public async Task<int> AddItemsAsync(Guid sectionId, IReadOnlyList<LiveSectionItem> items, CancellationToken cancellationToken = default)
    {
        // Inserted at once, each key once: two checks (or two sources sharing a key) recording the same item at the
        // same moment never fail; the second simply adds nothing.
        var added = 0;
        foreach (var item in items.Where(i => i.SectionId == sectionId).DistinctBy(i => i.ItemKey, StringComparer.Ordinal))
        {
            added += await db.Database.ExecuteSqlAsync($"""
                INSERT INTO live_section_items
                    (section_id, item_key, source_id, title, url, published_at, state, suggestion_id, first_seen_at, added_at)
                VALUES ({item.SectionId}, {item.ItemKey}, {item.SourceId}, {item.Title}, {item.Url}, {item.PublishedAt},
                        {item.State.ToString()}, {item.SuggestionId}, {DateTime.SpecifyKind(item.FirstSeenAt, DateTimeKind.Utc)},
                        {(item.AddedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null)})
                ON CONFLICT (section_id, item_key) DO NOTHING
                """, cancellationToken);
        }
        return added;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => SaveOrConflictAsync(db, cancellationToken);

    /// <summary>
    /// Saves; a section that changed since it was read (its <c>xmin</c>) is a conflict the caller may try again
    /// (409 for a request, a retry for a job).
    /// </summary>
    internal static async Task SaveOrConflictAsync(LiveSectionsDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            foreach (var entry in ex.Entries)
                await entry.ReloadAsync(CancellationToken.None);
            throw new Application.Common.ConflictException("The live section changed while this was handled. Try again.");
        }
    }
}

public sealed class SuggestionRepository(LiveSectionsDbContext db) : ISuggestionRepository
{
    public Task<Suggestion?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Suggestions.Include(s => s.Edits).FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<IReadOnlyList<Suggestion>> ListByDocumentAsync(
        Guid documentId, SuggestionStatus? status = null, CancellationToken cancellationToken = default)
    {
        var suggestions = db.Suggestions.Include(s => s.Edits).Where(s => s.DocumentId == documentId);
        if (status is { } wanted)
            suggestions = suggestions.Where(s => s.Status == wanted);
        return await suggestions.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Suggestion>> ListPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        await db.Suggestions.Include(s => s.Edits)
            .Where(s => s.SectionId == sectionId && s.Status == SuggestionStatus.Pending)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The suggestions <c>s</c> of a workspace that wait for someone. <c>{0}</c> is the workspace, <c>{1}</c> the documents the
    /// reader can't change.
    /// </summary>
    private const string Waiting = """
        FROM suggestions AS s
        JOIN documents AS d ON d.id = s.document_id
        JOIN "Projects" AS p ON p."Id" = d.project_id
        WHERE s.workspace_id = {0} AND s.document_id <> ALL ({1}) AND s.status = 'Pending' AND s.blocks <> '[]'::jsonb
          AND d.deleted_at IS NULL AND p."ArchivedAt" IS NULL
        """;

    public async Task<int> CountWaitingAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default) =>
        (await db.Database.SqlQuery<int>(FormattableStringFactory.Create(
            $"SELECT COUNT(*)::int AS \"Value\" {Waiting}", workspaceId, hidden.ToArray())).ToListAsync(cancellationToken))[0];

    public async Task<IReadOnlyList<Guid>> ListWaitingDocumentsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken = default) =>
        await db.Database.SqlQuery<Guid>(FormattableStringFactory.Create(
            $"SELECT DISTINCT s.document_id AS \"Value\" {Waiting}", workspaceId, hidden.ToArray())).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Suggestion>> ListWaitingAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> hidden, int limit, CancellationToken cancellationToken = default)
    {
        var ids = await db.Database.SqlQuery<Guid>(FormattableStringFactory.Create($$"""
            SELECT s.id AS "Value"
            {{Waiting}}
            ORDER BY MAX(s.created_at) OVER (PARTITION BY s.document_id) DESC, s.document_id, s.created_at, s.id
            LIMIT {2}
            """, workspaceId, hidden.ToArray(), limit)).ToListAsync(cancellationToken);
        var list = await db.Suggestions.Include(s => s.Edits).AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(cancellationToken);
        return list.OrderBy(s => ids.IndexOf(s.Id)).ToList();
    }

    public async Task<IReadOnlyList<Suggestion>> ListAppliedAsync(
        IReadOnlyCollection<Guid> documentIds, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        await db.Suggestions.AsNoTracking()
            .Where(s => documentIds.Contains(s.DocumentId) && s.ResolvedAt >= from && s.ResolvedAt < to
                        && (s.Status == SuggestionStatus.Accepted || s.Status == SuggestionStatus.PartiallyAccepted))
            .OrderByDescending(s => s.ResolvedAt).ToListAsync(cancellationToken);

    public async Task<ILookup<Guid, SuggestionChange>> ListChangesAsync(
        IReadOnlyCollection<Guid> suggestionIds, CancellationToken cancellationToken = default)
    {
        var ids = suggestionIds.ToArray();
        var texts = ids.Select(id => id.ToString()).ToArray();
        var changes = await db.Database.SqlQuery<string>($"""
            SELECT c.value::text AS "Value"
            FROM document_projections AS p
            CROSS JOIN LATERAL jsonb_array_elements(p.projection -> 'changes') WITH ORDINALITY AS c(value, position)
            WHERE p.document_id IN (SELECT document_id FROM suggestions WHERE id = ANY({ids})) AND c.value ->> 'suggestionId' = ANY({texts})
            ORDER BY p.document_id, c.position
            """).ToListAsync(cancellationToken);
        return changes.Select(json => JsonSerializer.Deserialize<SuggestionChange>(json, JsonSerializerOptions.Web)!).ToLookup(c => c.SuggestionId);
    }

    public async Task<IReadOnlyList<Suggestion>> ListRejectedAsync(
        Guid documentId, Guid? sectionId, int limit, CancellationToken cancellationToken = default) =>
        await db.Suggestions.Include(s => s.Edits).AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.SectionId == sectionId && s.AuthorKind != SuggestionAuthorKind.Person &&
                        (sectionId == null || s.AuthorKind == SuggestionAuthorKind.Section) &&
                        (s.Status == SuggestionStatus.Rejected || s.Status == SuggestionStatus.PartiallyAccepted))
            .OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListPendingIdsBySectionsAsync(
        IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        if (sectionIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<Guid>>();
        var ids = sectionIds.Distinct().ToList();
        var rows = await db.Suggestions
            .Where(s => s.SectionId != null && ids.Contains(s.SectionId.Value) && s.Status == SuggestionStatus.Pending)
            .OrderBy(s => s.CreatedAt)
            .Select(s => new { SectionId = s.SectionId!.Value, s.Id })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.SectionId).ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(r => r.Id).ToList());
    }

    public Task<int> CountPendingBySectionAsync(Guid sectionId, CancellationToken cancellationToken = default) =>
        db.Suggestions.CountAsync(s => s.SectionId == sectionId && s.Status == SuggestionStatus.Pending, cancellationToken);

    public async Task<IReadOnlyList<Suggestion>> ListOrphanedAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default)
    {
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT s.id AS "Value"
            FROM suggestions AS s
            JOIN document_projections AS p ON p.document_id = s.document_id
            WHERE s.status = 'Pending' AND p.updated_at > s.created_at + {margin}
              AND NOT (p.projection -> 'suggestions' @> jsonb_build_array(jsonb_build_object('id', s.id::text)))
              AND (s.author_kind <> 'Person' OR EXISTS (SELECT 1 FROM suggestion_edits AS e WHERE e.suggestion_id = s.id))
            ORDER BY s.created_at, s.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return ids.Count == 0 ? [] : await db.Suggestions.Include(s => s.Edits).Where(s => ids.Contains(s.Id)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Suggestion>> ListUnsettledAsync(TimeSpan margin, int limit, CancellationToken cancellationToken = default)
    {
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT s.id AS "Value"
            FROM suggestions AS s
            JOIN document_projections AS p ON p.document_id = s.document_id
            WHERE s.status = 'Pending' AND s.author_kind IN ('Assistant', 'Agent') AND s.blocks = '[]'::jsonb
              AND p.updated_at > s.created_at + {margin}
              AND p.projection -> 'suggestions' @> jsonb_build_array(jsonb_build_object('id', s.id::text))
            ORDER BY s.created_at, s.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return ids.Count == 0 ? [] : await db.Suggestions.Include(s => s.Edits).Where(s => ids.Contains(s.Id)).ToListAsync(cancellationToken);
    }

    public async Task<string?> AppliedModeAsync(Guid documentId, Guid suggestionId, CancellationToken cancellationToken = default)
    {
        // The collab service's table (one database): a row means the patch went in, stored with its state.
        var modes = await db.Database.SqlQuery<string>($"""
            SELECT coalesce(mode, '') AS "Value" FROM document_applied_changes
            WHERE document_id = {documentId} AND change_id = {suggestionId} AND kind = 'Patch'
            """).ToListAsync(cancellationToken);
        return modes.Count == 0 ? null : modes[0];
    }

    public async Task<Suggestion?> FindOpenForPersonAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default)
    {
        // A person has one or two pending suggestions on a document; whether anything of one is resolved is in jsonb.
        var pending = await db.Suggestions.Include(s => s.Edits)
            .Where(s => s.DocumentId == documentId && s.AuthorKind == SuggestionAuthorKind.Person && s.AuthorUserId == userId
                        && s.Status == SuggestionStatus.Pending)
            .OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id)
            .Take(20)
            .ToListAsync(cancellationToken);
        return pending.FirstOrDefault(s => s.IsOpenFor(userId));
    }

    public async Task<IReadOnlyList<Suggestion>> ListPendingForPeopleInChangedDocumentsAsync(
        DateTime changedAfter, int limit, CancellationToken cancellationToken = default)
    {
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT s.id AS "Value"
            FROM suggestions AS s
            JOIN document_projections AS p ON p.document_id = s.document_id
            WHERE s.status = 'Pending' AND s.author_kind = 'Person' AND p.updated_at > {DateTime.SpecifyKind(changedAfter, DateTimeKind.Utc)}
            ORDER BY s.created_at, s.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return ids.Count == 0 ? [] : await db.Suggestions.Include(s => s.Edits).Where(s => ids.Contains(s.Id))
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Suggestion>> ListEmptyForPeopleAsync(DateTime createdBefore, int limit, CancellationToken cancellationToken = default) =>
        await db.Suggestions.Include(s => s.Edits)
            .Where(s => s.Status == SuggestionStatus.Pending && s.AuthorKind == SuggestionAuthorKind.Person && s.CreatedAt < createdBefore
                        && !s.Edits.Any())
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public async Task AddAsync(Suggestion suggestion, CancellationToken cancellationToken = default) =>
        await db.Suggestions.AddAsync(suggestion, cancellationToken);

    public void Remove(Suggestion suggestion) => db.Suggestions.Remove(suggestion);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => LiveSectionRepository.SaveOrConflictAsync(db, cancellationToken);
}

public sealed class NotificationRepository(LiveSectionsDbContext db) : INotificationRepository
{
    private static readonly ListOrder<Notification> Newest =
        ListOrder<Notification>.ByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id);

    public async Task<ListPage<Notification>> ListAsync(
        Guid userId, NotificationFilter filter, string? cursor, int? limit, CancellationToken cancellationToken = default)
    {
        var notifications = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (filter.Unread)
            notifications = notifications.Where(n => n.ReadAt == null);
        if (filter.Kinds is { } kinds)
            notifications = notifications.Where(n => kinds.Contains(n.Kind));
        if (filter.Since is { } since)
            notifications = notifications.Where(n => n.CreatedAt > since);
        if (filter.Until is { } until)
            notifications = notifications.Where(n => n.CreatedAt <= until);
        return await Newest.PageAsync(notifications, cursor, limit, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, DateTime>> ListUnreadPeopleAsync(
        IReadOnlyCollection<NotificationKind> kinds, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        await db.Notifications.Where(n => n.ReadAt == null && kinds.Contains(n.Kind) && n.CreatedAt > from && n.CreatedAt <= to)
            .GroupBy(n => n.UserId).Select(own => new { own.Key, Latest = own.Max(n => n.CreatedAt) })
            .ToDictionaryAsync(own => own.Key, own => own.Latest, cancellationToken);

    public async Task MarkReadAsync(Guid userId, IReadOnlyCollection<Guid>? ids, DateTime now, CancellationToken cancellationToken = default) =>
        await db.Notifications
            .Where(n => n.UserId == userId && n.ReadAt == null && (ids == null || ids.Contains(n.Id)))
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), cancellationToken);

    public Task<Notification?> FindUnreadAsync(
        Guid userId, NotificationKind kind, NotificationSubject subject, CancellationToken cancellationToken = default) =>
        db.Notifications.FirstOrDefaultAsync(
            n => n.UserId == userId && n.Kind == kind && n.ReadAt == null && n.DocumentId == subject.DocumentId
                 && n.SectionId == subject.SectionId && n.ThreadId == subject.ThreadId && n.SuggestionId == subject.SuggestionId,
            cancellationToken);

    public async Task DeleteByThreadAsync(Guid threadId, CancellationToken cancellationToken = default) =>
        await db.Notifications.Where(n => n.ThreadId == threadId).ExecuteDeleteAsync(cancellationToken);

    public async Task MarkReadAsync(
        NotificationSubject subject, IReadOnlyCollection<NotificationKind> kinds, DateTime now, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        await db.Notifications
            .Where(n => n.DocumentId == subject.DocumentId && n.SectionId == subject.SectionId && n.ThreadId == subject.ThreadId
                        && n.SuggestionId == subject.SuggestionId && kinds.Contains(n.Kind) && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, at), cancellationToken);
    }

    public async Task AddAsync(Notification notification, CancellationToken cancellationToken = default) =>
        await db.Notifications.AddAsync(notification, cancellationToken);

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await LiveSectionRepository.SaveOrConflictAsync(db, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                                           {
                                               SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UnreadSubjectIndex
                                           })
        {
            foreach (var entry in db.ChangeTracker.Entries<Notification>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
            throw new DuplicateNotificationException();
        }
    }

    /// <summary>
    /// The unique index that keeps one unread notification per person, kind and subject (migration
    /// <c>NotificationsUnreadOnce</c>; an expression index, so the model doesn't hold it).
    /// </summary>
    public const string UnreadSubjectIndex = "ux_notifications_unread_subject";
}
