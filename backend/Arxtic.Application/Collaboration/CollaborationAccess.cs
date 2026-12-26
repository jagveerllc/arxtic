using Arxtic.Application.Documents;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Collaboration;

/// <summary>
/// Access to comments, threads and person suggestions, always through <see cref="IDocumentAccessResolver"/> (CONTRACTS
/// C16.1, C19.5). Members reach them under <c>/api/workspaces/{slug}</c>, where a document of another workspace than
/// the route's is not found; everyone else under <c>/api/shared</c> (no slug). No access is 404, never 403, so a
/// document's existence isn't revealed; a level too low for the action is 403.
/// </summary>
public static class CollaborationAccess
{
    public static async Task<DocumentCaller> RequireAsync(
        IDocumentAccessResolver resolver,
        string? requesterSub,
        string? workspaceSlug,
        Guid documentId,
        DocumentAccessLevel needed,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            throw new RuleException(403, "Authentication is required.");
        var caller = await resolver.ResolveAsync(requesterSub, documentId, cancellationToken);
        if (caller is null || (workspaceSlug is not null && !string.Equals(caller.Workspace.Slug, workspaceSlug, StringComparison.Ordinal)))
            throw new RuleException(404, "Document not found.");
        Require(caller, needed);
        return caller;
    }

    /// <summary>The thread and the caller's access to its document; a thread they can't reach is not found.</summary>
    public static async Task<(DocumentCaller Caller, CommentThread Thread)> RequireThreadAsync(
        IDocumentAccessResolver resolver,
        ICommentRepository comments,
        string? requesterSub,
        string? workspaceSlug,
        Guid threadId,
        DocumentAccessLevel needed,
        CancellationToken cancellationToken)
    {
        var thread = await comments.GetThreadAsync(threadId, cancellationToken) ?? throw new RuleException(404, "Comment thread not found.");
        return (await RequireOrNotFoundAsync(resolver, requesterSub, workspaceSlug, thread.DocumentId, needed, "Comment thread not found.", cancellationToken),
            thread);
    }

    /// <summary>The comment, its thread and the caller's access to its document; a comment they can't reach is not found.</summary>
    public static async Task<(DocumentCaller Caller, CommentThread Thread, Comment Comment)> RequireCommentAsync(
        IDocumentAccessResolver resolver,
        ICommentRepository comments,
        string? requesterSub,
        string? workspaceSlug,
        Guid commentId,
        DocumentAccessLevel needed,
        CancellationToken cancellationToken)
    {
        var thread = await comments.GetThreadOfCommentAsync(commentId, cancellationToken) ?? throw new RuleException(404, "Comment not found.");
        var caller = await RequireOrNotFoundAsync(resolver, requesterSub, workspaceSlug, thread.DocumentId, needed, "Comment not found.", cancellationToken);
        return (caller, thread, thread.Comments.Single(c => c.Id == commentId));
    }

    /// <summary>403 when the caller's level is below <paramref name="needed"/>.</summary>
    public static void Require(DocumentCaller caller, DocumentAccessLevel needed)
    {
        if (caller.Level >= needed)
            return;
        throw new RuleException(403, needed switch
        {
            DocumentAccessLevel.Edit => "You can't change this document.",
            DocumentAccessLevel.Suggest => "You can't suggest changes to this document.",
            _ => "You can view this document, but not comment on it."
        });
    }

    /// <summary>
    /// The people among <paramref name="userIds"/> whose level on the document is at least <paramref name="minimum"/>
    /// now, with their access. Unknown ids and people without access are left out, and nothing says which.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, DocumentCaller>> ReadersAsync(
        IDocumentAccessResolver resolver,
        IUserRepository users,
        IEnumerable<Guid> userIds,
        Guid documentId,
        DocumentAccessLevel minimum,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToList();
        var readers = new Dictionary<Guid, DocumentCaller>();
        if (ids.Count == 0)
            return readers;
        foreach (var user in await users.GetByIdsAsync(ids, cancellationToken))
        {
            if (await resolver.ResolveAsync(user.Sub, documentId, cancellationToken) is { } reader && reader.Level >= minimum)
                readers[user.Id] = reader;
        }
        return readers;
    }

    private static async Task<DocumentCaller> RequireOrNotFoundAsync(
        IDocumentAccessResolver resolver, string? requesterSub, string? workspaceSlug, Guid documentId, DocumentAccessLevel needed,
        string notFound, CancellationToken cancellationToken)
    {
        DocumentCaller caller;
        try
        {
            caller = await RequireAsync(resolver, requesterSub, workspaceSlug, documentId, DocumentAccessLevel.View, cancellationToken);
        }
        catch (RuleException refused) when (refused.Status == 404)
        {
            throw new RuleException(404, notFound);
        }
        Require(caller, needed);
        return caller;
    }
}
