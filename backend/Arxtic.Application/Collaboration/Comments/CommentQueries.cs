using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using FluentValidation;
using Jagveer.Platform.Contracts;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>Which threads a list returns.</summary>
public enum CommentThreadFilter
{
    All,
    Open,
    Resolved
}

/// <summary>
/// A document's threads (Comment level or more), newest activity first. A thread whose marks the document's stored
/// projection no longer lists is Detached (stored now, lazily), and Anchored again if they come back.
/// </summary>
public sealed record ListCommentThreadsQuery(
    string Sub, string? WorkspaceSlug, Guid DocumentId, CommentThreadFilter Status, string? Cursor, int? Limit)
    : IRequest<ListPage<CommentThreadView>>;

public sealed class ListCommentThreadsQueryValidator : AbstractValidator<ListCommentThreadsQuery>
{
    public ListCommentThreadsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListCommentThreadsQueryHandler(
    IDocumentAccessResolver resolver,
    ICommentRepository comments,
    CommentViewBuilder views,
    TimeProvider time,
    ILogger<ListCommentThreadsQueryHandler> logger) : IRequestHandler<ListCommentThreadsQuery, ListPage<CommentThreadView>>
{
    public async Task<ListPage<CommentThreadView>> Handle(ListCommentThreadsQuery request, CancellationToken cancellationToken)
    {
        var caller = await CollaborationAccess.RequireAsync(
            resolver, request.Sub, request.WorkspaceSlug, request.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
        var status = request.Status switch
        {
            CommentThreadFilter.Open => CommentThreadStatus.Open,
            CommentThreadFilter.Resolved => CommentThreadStatus.Resolved,
            _ => (CommentThreadStatus?)null
        };
        var page = await comments.ListThreadsAsync(caller.Document.Id, status, request.Cursor, request.Limit, cancellationToken);
        await ObserveMarksAsync(page.Items, cancellationToken);
        return page.With(await views.ThreadsAsync(caller, page.Items, cancellationToken));
    }

    /// <summary>
    /// Detached or Anchored, from the stored projection's <c>threads</c>. Only a projection stored after a thread was
    /// started can say its marks are gone; one stored before it doesn't know it yet.
    /// </summary>
    private async Task ObserveMarksAsync(IReadOnlyList<CommentThread> threads, CancellationToken cancellationToken)
    {
        if (!threads.Any(t => t.IsAnchored))
            return;
        var stored = await comments.GetStoredThreadsAsync(threads[0].DocumentId, cancellationToken);
        if (stored is null)
            return;
        var marks = stored.Threads.GroupBy(t => t.ThreadId).ToDictionary(g => g.Key, g => g.First());
        var now = time.GetUtcNow().UtcDateTime;
        var changed = false;
        foreach (var thread in threads.Where(t => t.IsAnchored && stored.UpdatedAt > t.CreatedAt))
            changed |= thread.ObserveMarks(marks.TryGetValue(thread.Id, out var mark), mark?.Blocks, now);
        if (!changed)
            return;
        try
        {
            await comments.SaveChangesAsync(cancellationToken);
        }
        catch (ConflictException)
        {
            // Someone changed a thread meanwhile: the next read stores the state.
            logger.LogDebug("Anchor states of document {DocumentId} weren't stored: a thread changed meanwhile", threads[0].DocumentId);
        }
    }
}

/// <summary>
/// The people who can be mentioned on a document (Comment level or more): those whose level is Comment or more now,
/// whose name (or a word of it) starts with <see cref="Q"/>, at most <see cref="Limit"/>, by name. The caller is
/// left out. Only names: no handles or emails.
/// </summary>
public sealed record ListMentionCandidatesQuery(string Sub, string? WorkspaceSlug, Guid DocumentId, string? Q)
    : IRequest<IReadOnlyList<MentionCandidateView>>
{
    public const int Limit = 20;
}

public sealed class ListMentionCandidatesQueryValidator : AbstractValidator<ListMentionCandidatesQuery>
{
    public ListMentionCandidatesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Q).MaximumLength(100);
    }
}

public sealed class ListMentionCandidatesQueryHandler(
    IDocumentAccessResolver resolver,
    IUserRepository users,
    IDocumentAudience audience) : IRequestHandler<ListMentionCandidatesQuery, IReadOnlyList<MentionCandidateView>>
{
    public async Task<IReadOnlyList<MentionCandidateView>> Handle(ListMentionCandidatesQuery request, CancellationToken cancellationToken)
    {
        var caller = await CollaborationAccess.RequireAsync(
            resolver, request.Sub, request.WorkspaceSlug, request.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
        var q = request.Q?.Trim() ?? string.Empty;
        var people = (await users.GetByIdsAsync(await audience.ListPeopleAsync(caller.Document, cancellationToken), cancellationToken))
            .Where(u => u.Id != caller.User.Id)
            .Select(u => (User: u, Name: UserRef.From(u).Name))
            .Where(p => q.Length == 0 || NameMatches(p.Name, q))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.User.Id);

        var found = new List<MentionCandidateView>();
        foreach (var (user, name) in people)
        {
            if (await resolver.ResolveAsync(user.Sub, caller.Document.Id, cancellationToken) is { Level: >= DocumentAccessLevel.Comment } reader)
                found.Add(new MentionCandidateView(user.Id, name, reader.IsGuest));
            if (found.Count == ListMentionCandidatesQuery.Limit)
                break;
        }
        return found;
    }

    private static bool NameMatches(string name, string q) =>
        name.StartsWith(q, StringComparison.OrdinalIgnoreCase)
        || name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith(q, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Everyone who might have access to a document: its workspace's members and the people it is shared with.</summary>
public interface IDocumentAudience
{
    Task<IReadOnlyList<Guid>> ListPeopleAsync(Domain.Documents.Document document, CancellationToken cancellationToken);
}

/// <summary><see cref="IDocumentAudience"/>: the workspace's members, and everyone with a share on the document.</summary>
public sealed class DocumentAudience(Domain.Workspaces.IWorkspaceRepository workspaces, Domain.Documents.IDocumentSharingRepository sharing)
    : IDocumentAudience
{
    public async Task<IReadOnlyList<Guid>> ListPeopleAsync(Domain.Documents.Document document, CancellationToken cancellationToken) =>
        (await workspaces.ListMembersAsync(document.WorkspaceId, cancellationToken)).Select(m => m.UserId)
            .Concat((await sharing.ListSharesAsync(document.Id, cancellationToken)).Select(s => s.UserId))
            .Distinct()
            .ToList();
}
