using System.Text.Json;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// <c>section_embeds</c> (CONTRACTS C42.4), and the reads around it: the embeds of stored projections for the sweep, its
/// place in <c>sweep_cursors</c> (the table <c>DocumentMentionSweep</c> keeps its own place in, under another name), and
/// the picker's search over <c>live_sections</c> and <c>documents</c>, all one database.
/// </summary>
public sealed class SectionEmbedRepository(DocumentsDbContext db) : ISectionEmbedRepository
{
    public async Task<IReadOnlyList<ProjectionEmbeds>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(after.UpdatedAt, DateTimeKind.Utc);
        var rows = await db.Database.SqlQuery<UpdatedRow>($"""
            SELECT p.document_id AS "DocumentId", d.workspace_id AS "WorkspaceId", p.updated_at AS "UpdatedAt",
                   coalesce(p.projection -> 'embeds', '[]'::jsonb)::text AS "Json"
            FROM document_projections AS p
            JOIN documents AS d ON d.id = p.document_id
            WHERE (p.updated_at, p.document_id) > ({at}, {after.DocumentId}) AND p.updated_at < now() - {settle}
            ORDER BY p.updated_at, p.document_id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return rows.Select(r => new ProjectionEmbeds(r.DocumentId, r.WorkspaceId, DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc), Embeds(r.Json)))
            .ToList();
    }

    public async Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default)
    {
        var rows = await db.Database.SqlQuery<CursorRow>($"""
            SELECT position_at AS "PositionAt", position_id AS "PositionId" FROM sweep_cursors WHERE name = {name}
            """).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : new ProjectionCursor(DateTime.SpecifyKind(rows[0].PositionAt, DateTimeKind.Utc), rows[0].PositionId);
    }

    public async Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO sweep_cursors (name, position_at, position_id)
            VALUES ({name}, {DateTime.SpecifyKind(cursor.UpdatedAt, DateTimeKind.Utc)}, {cursor.DocumentId})
            ON CONFLICT (name) DO UPDATE SET position_at = excluded.position_at, position_id = excluded.position_id
            """, cancellationToken);

    public async Task<IReadOnlyList<SectionEmbed>> ListByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.SectionEmbeds.AsNoTracking().Where(e => e.DocumentId == documentId).OrderBy(e => e.BlockId).ToListAsync(cancellationToken);

    public async Task ReplaceAsync(
        Guid documentId, Guid workspaceId, IReadOnlyList<HostEmbed> embeds, IReadOnlyDictionary<Guid, Guid> sources, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var wanted = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var embed in embeds)
            wanted.TryAdd(embed.Block, embed.SectionId);

        Dictionary<Guid, Guid> remembered = [];
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            var ct = cancellationToken;
            Detach();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var existing = await db.SectionEmbeds.Where(e => e.DocumentId == documentId).ToListAsync(ct);
            remembered = await RememberedSourcesAsync(existing, ct);
            foreach (var row in existing)
            {
                if (wanted.TryGetValue(row.BlockId, out var sectionId))
                    row.Seen(sectionId, SourceOf(sectionId), at);
                else
                    db.SectionEmbeds.Remove(row);
            }
            foreach (var (block, sectionId) in wanted)
            {
                if (existing.All(e => e.BlockId != block))
                    db.SectionEmbeds.Add(new SectionEmbed(documentId, block, sectionId, workspaceId, SourceOf(sectionId), at));
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            Detach();
        });

        // The section's document: where it is now, else where a row remembers it was (a section is in one document, so
        // what any row of the workspace remembers holds for every embed of it, including one whose block got a new ID).
        Guid? SourceOf(Guid sectionId) =>
            sources.TryGetValue(sectionId, out var source) ? source : remembered.TryGetValue(sectionId, out var kept) ? kept : null;

        async Task<Dictionary<Guid, Guid>> RememberedSourcesAsync(List<SectionEmbed> existing, CancellationToken ct)
        {
            var missing = wanted.Values.Where(id => !sources.ContainsKey(id)).Distinct().ToList();
            if (missing.Count == 0)
                return [];
            var rows = existing.Where(e => e.SourceDocumentId is not null && missing.Contains(e.SectionId))
                .Select(e => (e.SectionId, Source: e.SourceDocumentId!.Value, e.LastSeenAt))
                .ToList();
            rows.AddRange((await db.SectionEmbeds.AsNoTracking()
                    .Where(e => e.WorkspaceId == workspaceId && e.DocumentId != documentId && e.SourceDocumentId != null &&
                                missing.Contains(e.SectionId))
                    .Select(e => new { e.SectionId, e.SourceDocumentId, e.LastSeenAt })
                    .ToListAsync(ct))
                .Select(e => (e.SectionId, Source: e.SourceDocumentId!.Value, e.LastSeenAt)));
            return rows.GroupBy(r => r.SectionId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.LastSeenAt).Source);
        }

        // Only these rows: other repositories share the context within a request or a sweep cycle.
        void Detach()
        {
            foreach (var entry in db.ChangeTracker.Entries<SectionEmbed>().ToList())
                entry.State = EntityState.Detached;
        }
    }

    public async Task<Guid?> GetSourceDocumentAsync(Guid documentId, Guid sectionId, CancellationToken cancellationToken = default) =>
        await db.SectionEmbeds.AsNoTracking()
            .Where(e => e.DocumentId == documentId && e.SectionId == sectionId && e.SourceDocumentId != null)
            .OrderByDescending(e => e.LastSeenAt)
            .Select(e => e.SourceDocumentId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<EmbeddableSectionRow>> SearchSectionsAsync(
        Guid workspaceId, string? query, IReadOnlyCollection<Guid> excluded, Guid? valuesFor, int limit,
        CancellationToken cancellationToken = default)
    {
        var pattern = string.IsNullOrWhiteSpace(query) ? "%" : $"%{EscapeLike(query.Trim())}%";
        var without = excluded.ToArray();
        var detached = nameof(LiveSectionStatus.Detached);
        var rows = await db.Database.SqlQuery<SectionRow>($"""
            SELECT s.id AS "SectionId", s.title AS "Title", s.document_id AS "DocumentId", d.title AS "DocumentTitle",
                   s.mode AS "Mode", s.last_changed_at AS "LastChangedAt", v.value AS "Value"
            FROM live_sections AS s
            JOIN documents AS d ON d.id = s.document_id
            LEFT JOIN LATERAL (
                SELECT x ->> 'value' AS value
                FROM document_projections AS p, jsonb_array_elements(p.projection -> 'sections') AS x
                WHERE p.document_id = d.id AND x ->> 'sectionId' = s.id::text
                LIMIT 1) AS v ON {valuesFor}::uuid IS NOT NULL
            WHERE s.workspace_id = {workspaceId} AND d.workspace_id = {workspaceId} AND d.deleted_at IS NULL
              AND s.status <> {detached} AND s.document_id <> ALL ({without})
              AND (s.title ILIKE {pattern} ESCAPE '\' OR d.title ILIKE {pattern} ESCAPE '\')
              AND ({valuesFor}::uuid IS NULL OR v.value IS NOT NULL AND (d.id = {valuesFor} OR NOT d.restricted))
            ORDER BY s.last_changed_at DESC NULLS LAST, s.title, s.id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return rows.Select(r => new EmbeddableSectionRow(
                r.SectionId, r.Title, r.DocumentId, r.DocumentTitle,
                Enum.TryParse<LiveSectionMode>(r.Mode, out var mode) ? mode : LiveSectionMode.KeepCurrent,
                r.LastChangedAt is { } changed ? DateTime.SpecifyKind(changed, DateTimeKind.Utc) : null, r.Value))
            .ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> ListHostsAsync(
        Guid workspaceId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        if (sectionIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<Guid>>();
        var ids = sectionIds.Distinct().ToArray();
        var rows = await db.Database.SqlQuery<HostRow>($"""
            SELECT e.section_id AS "SectionId", e.document_id AS "DocumentId"
            FROM section_embeds AS e
            JOIN documents AS d ON d.id = e.document_id
            WHERE e.section_id = ANY ({ids}) AND e.workspace_id = {workspaceId} AND d.workspace_id = {workspaceId} AND d.deleted_at IS NULL
            UNION
            SELECT v.section_id, v.document_id
            FROM live_values AS v
            JOIN documents AS d ON d.id = v.document_id
            JOIN live_sections AS s ON s.id = v.section_id AND s.document_id <> d.id
            JOIN document_projections AS p ON p.document_id = d.id
            WHERE v.section_id = ANY ({ids}) AND d.workspace_id = {workspaceId} AND d.deleted_at IS NULL
              AND p.projection -> 'values' @> jsonb_build_array(jsonb_build_object('sectionId', v.section_id::text))
            """).ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.SectionId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(r => r.DocumentId).OrderBy(id => id).ToList());
    }

    public async Task KeepValuesAsync(Guid documentId, IReadOnlyCollection<Guid> sectionIds, CancellationToken cancellationToken = default)
    {
        if (sectionIds.Count > 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO live_values (document_id, section_id)
                SELECT {documentId}, id FROM unnest({sectionIds.Distinct().ToArray()}) AS id
                ON CONFLICT DO NOTHING
                """, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> ListKeptValuesAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        await db.LiveValues.AsNoTracking().Where(v => v.DocumentId == documentId).Select(v => v.SectionId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<OutdatedValue>> ListOutdatedValuesAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var ids = documentIds.ToArray();
        return await db.Database.SqlQuery<OutdatedValue>($"""
            SELECT h.id AS "DocumentId", s.id AS "SectionId", x ->> 'value' AS "Text"
            FROM live_values AS v
            JOIN documents AS h ON h.id = v.document_id AND h.deleted_at IS NULL
            JOIN document_projections AS hp ON hp.document_id = h.id
            JOIN live_sections AS s ON s.id = v.section_id AND s.workspace_id = h.workspace_id
            JOIN documents AS d ON d.id = s.document_id AND d.deleted_at IS NULL AND (d.id = h.id OR NOT d.restricted)
            JOIN document_projections AS dp ON dp.document_id = d.id
            CROSS JOIN LATERAL jsonb_array_elements(dp.projection -> 'sections') AS x
            WHERE (h.id = ANY ({ids}) OR d.id = ANY ({ids})) AND x ->> 'sectionId' = s.id::text AND x ->> 'value' IS NOT NULL
              AND EXISTS (
                SELECT 1 FROM jsonb_array_elements(hp.projection -> 'values') AS n
                WHERE n ->> 'sectionId' = s.id::text AND n ->> 'text' <> x ->> 'value')
            ORDER BY h.id, s.id
            """).ToListAsync(cancellationToken);
    }

    /// <summary>The projection's <c>embeds</c>, read leniently: an entry without a block or a UUID section is left out.</summary>
    internal static IReadOnlyList<HostEmbed> Embeds(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];
            var embeds = new List<HostEmbed>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("block", out var block) || block.ValueKind != JsonValueKind.String
                    || block.GetString() is not { Length: > 0 and <= 100 } blockId
                    || !entry.TryGetProperty("sectionId", out var section) || section.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(section.GetString(), "D", out var sectionId))
                    continue;
                embeds.Add(new HostEmbed(blockId, sectionId));
            }
            return embeds;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    internal sealed class UpdatedRow
    {
        public Guid DocumentId { get; set; }
        public Guid WorkspaceId { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string Json { get; set; } = "[]";
    }

    internal sealed class CursorRow
    {
        public DateTime PositionAt { get; set; }
        public Guid PositionId { get; set; }
    }

    internal sealed class SectionRow
    {
        public Guid SectionId { get; set; }
        public string Title { get; set; } = string.Empty;
        public Guid DocumentId { get; set; }
        public string DocumentTitle { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public DateTime? LastChangedAt { get; set; }
        public string? Value { get; set; }
    }

    internal sealed class HostRow
    {
        public Guid SectionId { get; set; }
        public Guid DocumentId { get; set; }
    }
}
