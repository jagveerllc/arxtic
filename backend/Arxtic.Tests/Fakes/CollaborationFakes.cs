using Arxtic.Application.Documents;
using Arxtic.Application.Entitlements;
using Arxtic.Domain;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Fakes;

/// <summary>Comment threads in memory; the stored projections' <c>threads</c> come from <see cref="StoredThreads"/>.</summary>
public sealed class InMemoryCommentRepository : ICommentRepository
{
    public List<CommentThread> Threads { get; } = [];
    public Func<Guid, StoredThreads?> StoredThreads { get; set; } = _ => null;
    public int SaveCount { get; private set; }

    /// <summary>The next save fails as if another writer saved the thread first (its <c>xmin</c>).</summary>
    public bool ConflictOnNextSave { get; set; }

    public Task<CommentThread?> GetThreadAsync(Guid threadId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Threads.FirstOrDefault(t => t.Id == threadId));

    public Task<CommentThread?> GetThreadOfCommentAsync(Guid commentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Threads.FirstOrDefault(t => t.Comments.Any(c => c.Id == commentId)));

    public Task<ListPage<CommentThread>> ListThreadsAsync(
        Guid documentId, CommentThreadStatus? status, string? cursor, int? limit, CancellationToken cancellationToken = default) =>
        Task.FromResult(Threads
            .Where(t => t.DocumentId == documentId && (status is null || t.Status == status))
            .OrderByDescending(t => t.LastActivityAt).ThenByDescending(t => t.Id)
            .Page(t => t.Id, cursor, limit));

    public Task<StoredThreads?> GetStoredThreadsAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(StoredThreads(documentId));

    public Task AddThreadAsync(CommentThread thread, CancellationToken cancellationToken = default)
    {
        Threads.Add(thread);
        return Task.CompletedTask;
    }

    public void RemoveThread(CommentThread thread) => Threads.Remove(thread);

    public Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        Threads.RemoveAll(t => t.DocumentId == documentId);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (ConflictOnNextSave)
        {
            ConflictOnNextSave = false;
            throw new Arxtic.Application.Common.ConflictException("The comment thread changed while this was handled. Try again.");
        }
        SaveCount++;
        return Task.CompletedTask;
    }

    public List<CommentReaction> Reactions { get; } = [];

    public Task<IReadOnlyList<CommentReaction>> ListReactionsAsync(IReadOnlyCollection<Guid> commentIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CommentReaction>>(Reactions.Where(r => commentIds.Contains(r.CommentId))
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.UserId).ToList());

    public Task<bool> TryAddReactionAsync(CommentReaction reaction, CancellationToken cancellationToken = default)
    {
        if (Reactions.Any(r => r.CommentId == reaction.CommentId && r.UserId == reaction.UserId && r.Reaction == reaction.Reaction))
            return Task.FromResult(false);
        Reactions.Add(reaction);
        return Task.FromResult(true);
    }

    public Task<bool> RemoveReactionAsync(Guid commentId, Guid userId, string reaction, CancellationToken cancellationToken = default) =>
        Task.FromResult(Reactions.RemoveAll(r => r.CommentId == commentId && r.UserId == userId && r.Reaction == reaction) > 0);

    public Task RemoveReactionsAsync(Guid commentId, CancellationToken cancellationToken = default)
    {
        Reactions.RemoveAll(r => r.CommentId == commentId);
        return Task.CompletedTask;
    }
}

/// <summary>Body mentions in memory; <see cref="Projections"/> are the stored projections' <c>mentions</c>.</summary>
public sealed class InMemoryDocumentMentionRepository : IDocumentMentionRepository
{
    public List<DocumentMention> Mentions { get; } = [];
    public Dictionary<Guid, (DateTime UpdatedAt, List<Guid> UserIds)> Projections { get; } = [];
    public Dictionary<string, ProjectionCursor> Cursors { get; } = [];

    public Task<IReadOnlyList<ProjectionMentions>> ListUpdatedAsync(
        ProjectionCursor after, TimeSpan settle, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProjectionMentions>>(Projections
            .Where(p => p.Value.UpdatedAt > after.UpdatedAt || (p.Value.UpdatedAt == after.UpdatedAt && p.Key.CompareTo(after.DocumentId) > 0))
            .Where(p => p.Value.UpdatedAt < DateTime.UtcNow - settle)
            .OrderBy(p => p.Value.UpdatedAt).ThenBy(p => p.Key)
            .Take(limit)
            .Select(p => new ProjectionMentions(p.Key, p.Value.UpdatedAt, p.Value.UserIds.Distinct().ToList()))
            .ToList());

    public Task<ProjectionCursor?> NewestAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Projections.OrderByDescending(p => p.Value.UpdatedAt).ThenByDescending(p => p.Key)
            .Select(p => new ProjectionCursor(p.Value.UpdatedAt, p.Key)).FirstOrDefault());

    public Task<bool> TryAddAsync(DocumentMention mention, CancellationToken cancellationToken = default)
    {
        if (Mentions.Any(m => m.DocumentId == mention.DocumentId && m.UserId == mention.UserId))
            return Task.FromResult(false);
        Mentions.Add(mention);
        return Task.FromResult(true);
    }

    public Task<DocumentMention?> GetAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Mentions.FirstOrDefault(m => m.DocumentId == documentId && m.UserId == userId));

    public Task<bool> TryMarkNotifiedAsync(Guid documentId, Guid userId, DateTime now, CancellationToken cancellationToken = default)
    {
        var mention = Mentions.FirstOrDefault(m => m.DocumentId == documentId && m.UserId == userId && m.NotifiedAt is null);
        if (mention is null)
            return Task.FromResult(false);
        Mentions.Remove(mention);
        var notified = new DocumentMention(documentId, userId, mention.FirstSeenAt);
        typeof(DocumentMention).GetProperty(nameof(DocumentMention.NotifiedAt))!.SetValue(notified, now);
        Mentions.Add(notified);
        return Task.FromResult(true);
    }

    public Task<ProjectionCursor?> GetCursorAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(Cursors.TryGetValue(name, out var cursor) ? cursor : null);

    public Task SetCursorAsync(string name, ProjectionCursor cursor, CancellationToken cancellationToken = default)
    {
        Cursors[name] = cursor;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Direct shares for tests, written to the in-memory sharing repository the real <see cref="IDocumentAccessResolver"/>
/// reads (C16.1: shares grant View or Comment, never Edit).
/// </summary>
public sealed class AccessGrants(InMemoryDocumentRepository documents, InMemoryDocumentSharingRepository sharing)
{
    public InMemoryDocumentSharingRepository Sharing { get; } = sharing;

    public void Grant(User user, Guid documentId, DocumentAccessLevel level)
    {
        var access = Enum.Parse<ShareAccess>(level.ToString());
        var existing = Sharing.Shares.FirstOrDefault(s => s.DocumentId == documentId && s.UserId == user.Id && s.Source == ShareSource.Direct);
        if (existing is not null)
            existing.ChangeAccess(access, DateTime.UtcNow);
        else
            Sharing.Shares.Add(DocumentShare.Direct(documents.Documents.Single(d => d.Id == documentId), user.Id, access, Guid.NewGuid(), DateTime.UtcNow));
    }

    public void Revoke(User user, Guid documentId) => Sharing.Shares.RemoveAll(s => s.DocumentId == documentId && s.UserId == user.Id);
}

public static class CollaborationFakes
{
    /// <summary>Comments, mentions and shares in memory; documents are reached through the real access resolver.</summary>
    public static IServiceCollection AddInMemoryCollaboration(
        this IServiceCollection services, InMemoryCommentRepository comments, InMemoryDocumentMentionRepository mentions, AccessGrants grants)
    {
        services.AddSingleton<ICommentRepository>(comments);
        services.AddSingleton<IDocumentMentionRepository>(mentions);
        services.AddSingleton<IDocumentSharingRepository>(grants.Sharing);
        return services;
    }
}
