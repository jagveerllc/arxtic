using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;

namespace Arxtic.Infrastructure.Collaboration;

public sealed class CommentRepository(CollaborationDbContext db) : ICommentRepository
{
    private static readonly ListOrder<CommentThread> NewestActivity =
        ListOrder<CommentThread>.ByDescending(t => t.LastActivityAt).ThenByDescending(t => t.Id);

    private IQueryable<CommentThread> Threads => db.Threads.Include(t => t.Comments).ThenInclude(c => c.Mentions);

    public Task<CommentThread?> GetThreadAsync(Guid threadId, CancellationToken cancellationToken = default) =>
        Threads.FirstOrDefaultAsync(t => t.Id == threadId, cancellationToken);

    public async Task<CommentThread?> GetThreadOfCommentAsync(Guid commentId, CancellationToken cancellationToken = default)
    {
        var threadId = await db.Comments.Where(c => c.Id == commentId).Select(c => (Guid?)c.ThreadId).FirstOrDefaultAsync(cancellationToken);
        return threadId is { } id ? await GetThreadAsync(id, cancellationToken) : null;
    }

    public Task<ListPage<CommentThread>> ListThreadsAsync(
        Guid documentId, CommentThreadStatus? status, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
        NewestActivity.PageAsync(
            Threads.AsSplitQuery().Where(t => t.DocumentId == documentId && (status == null || t.Status == status)), cursor, limit, cancellationToken);

    public async Task<StoredThreads?> GetStoredThreadsAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        // The collab service's table (one database): the projection's threads (C19.2), as it stored them.
        var rows = await db.Database.SqlQuery<StoredRow>($"""
            SELECT p.updated_at AS "UpdatedAt", coalesce(p.projection -> 'threads', '[]'::jsonb)::text AS "Json"
            FROM document_projections AS p
            WHERE p.document_id = {documentId}
            """).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : new StoredThreads(DateTime.SpecifyKind(rows[0].UpdatedAt, DateTimeKind.Utc), ProjectionLists.Threads(rows[0].Json));
    }

    public async Task AddThreadAsync(CommentThread thread, CancellationToken cancellationToken = default) =>
        await db.Threads.AddAsync(thread, cancellationToken);

    public void RemoveThread(CommentThread thread) => db.Threads.Remove(thread);

    public async Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        // Comments and their mentions go through the foreign keys.
        await db.Threads.Where(t => t.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
        await db.DocumentMentions.Where(m => m.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            foreach (var entry in ex.Entries)
                await entry.ReloadAsync(CancellationToken.None);
            throw new ConflictException("The comment thread changed while this was handled. Try again.");
        }
    }

    public async Task<IReadOnlyList<CommentReaction>> ListReactionsAsync(
        IReadOnlyCollection<Guid> commentIds, CancellationToken cancellationToken = default)
    {
        if (commentIds.Count == 0)
            return [];
        var ids = commentIds.Distinct().ToList();
        return await db.Reactions.AsNoTracking().Where(r => ids.Contains(r.CommentId))
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.UserId).ToListAsync(cancellationToken);
    }

    public async Task<bool> TryAddReactionAsync(CommentReaction reaction, CancellationToken cancellationToken = default) =>
        // Two adds at the same moment (a double click, two tabs) keep one row; the second finds it there.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO comment_reactions (comment_id, user_id, reaction, created_at)
            VALUES ({reaction.CommentId}, {reaction.UserId}, {reaction.Reaction}, {reaction.CreatedAt})
            ON CONFLICT (comment_id, user_id, reaction) DO NOTHING
            """, cancellationToken) == 1;

    public async Task<bool> RemoveReactionAsync(Guid commentId, Guid userId, string reaction, CancellationToken cancellationToken = default) =>
        await db.Reactions.Where(r => r.CommentId == commentId && r.UserId == userId && r.Reaction == reaction)
            .ExecuteDeleteAsync(cancellationToken) > 0;

    public async Task RemoveReactionsAsync(Guid commentId, CancellationToken cancellationToken = default) =>
        await db.Reactions.Where(r => r.CommentId == commentId).ExecuteDeleteAsync(cancellationToken);

    internal sealed class StoredRow
    {
        public DateTime UpdatedAt { get; set; }
        public string Json { get; set; } = "[]";
    }
}

public sealed class DocumentMentionRepository(CollaborationDbContext db) : IDocumentMentionRepository
{
    public async Task<IReadOnlyList<ProjectionMentions>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default)
    {
        var at = DateTime.SpecifyKind(after.UpdatedAt, DateTimeKind.Utc);
        var rows = await db.Database.SqlQuery<UpdatedRow>($"""
            SELECT p.document_id AS "DocumentId", p.updated_at AS "UpdatedAt",
                   coalesce(p.projection -> 'mentions', '[]'::jsonb)::text AS "Json"
            FROM document_projections AS p
            WHERE (p.updated_at, p.document_id) > ({at}, {after.DocumentId}) AND p.updated_at < now() - {settle}
            ORDER BY p.updated_at, p.document_id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
        return rows.Select(r => new ProjectionMentions(r.DocumentId, DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc), ProjectionLists.MentionedUsers(r.Json)))
            .ToList();
    }

    public async Task<ProjectionCursor?> NewestAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.Database.SqlQuery<NewestRow>($"""
            SELECT p.document_id AS "DocumentId", p.updated_at AS "UpdatedAt"
            FROM document_projections AS p
            ORDER BY p.updated_at DESC, p.document_id DESC
            LIMIT 1
            """).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : new ProjectionCursor(DateTime.SpecifyKind(rows[0].UpdatedAt, DateTimeKind.Utc), rows[0].DocumentId);
    }

    public async Task<bool> TryAddAsync(DocumentMention mention, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO document_mentions (document_id, user_id, first_seen_at, notified_at)
            VALUES ({mention.DocumentId}, {mention.UserId}, {DateTime.SpecifyKind(mention.FirstSeenAt, DateTimeKind.Utc)}, NULL)
            ON CONFLICT (document_id, user_id) DO NOTHING
            """, cancellationToken) == 1;

    public Task<DocumentMention?> GetAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        db.DocumentMentions.AsNoTracking().FirstOrDefaultAsync(m => m.DocumentId == documentId && m.UserId == userId, cancellationToken);

    public async Task<bool> TryMarkNotifiedAsync(Guid documentId, Guid userId, DateTime now, CancellationToken cancellationToken = default) =>
        await db.DocumentMentions
            .Where(m => m.DocumentId == documentId && m.UserId == userId && m.NotifiedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.NotifiedAt, DateTime.SpecifyKind(now, DateTimeKind.Utc)), cancellationToken) == 1;

    public async Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default) =>
        await db.SweepCursors.AsNoTracking().Where(c => c.Name == name)
            .Select(c => new ProjectionCursor(c.PositionAt, c.PositionId)).FirstOrDefaultAsync(cancellationToken) is { } cursor
            ? cursor with { UpdatedAt = DateTime.SpecifyKind(cursor.UpdatedAt, DateTimeKind.Utc) }
            : null;

    public async Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO sweep_cursors (name, position_at, position_id)
            VALUES ({name}, {DateTime.SpecifyKind(cursor.UpdatedAt, DateTimeKind.Utc)}, {cursor.DocumentId})
            ON CONFLICT (name) DO UPDATE SET position_at = excluded.position_at, position_id = excluded.position_id
            """, cancellationToken);

    internal sealed class UpdatedRow
    {
        public Guid DocumentId { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string Json { get; set; } = "[]";
    }

    internal sealed class NewestRow
    {
        public Guid DocumentId { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}

/// <summary>
/// The projection's <c>threads</c> and <c>mentions</c> lists (CONTRACTS C5 additions), read leniently: an entry whose
/// ID isn't a UUID, or that isn't shaped as expected, is left out.
/// </summary>
public static class ProjectionLists
{
    public static IReadOnlyList<ProjectionThread> Threads(string json)
    {
        var threads = new List<ProjectionThread>();
        foreach (var entry in Entries(json))
        {
            if (Id(entry, "threadId") is not { } id)
                continue;
            var blocks = entry.TryGetProperty("blocks", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.String).Select(b => b.GetString()!).ToList()
                : [];
            var quote = entry.TryGetProperty("quote", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()! : string.Empty;
            threads.Add(new ProjectionThread(id, blocks, quote));
        }
        return threads;
    }

    public static IReadOnlyList<Guid> MentionedUsers(string json) =>
        Entries(json).Select(e => Id(e, "id")).OfType<Guid>().Distinct().ToList();

    private static IEnumerable<JsonElement> Entries(string json)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return [];
        }
        return root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList() : [];
    }

    private static Guid? Id(JsonElement entry, string property) =>
        entry.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && Guid.TryParseExact(value.GetString(), "D", out var id) ? id : null;
}
