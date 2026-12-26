using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>
/// Saves a change to a thread. When another request saved the thread first (its <c>xmin</c>), the thread is reloaded,
/// <paramref name="reapply"/> applies the change again to the fresh copy, and it is saved again.
/// </summary>
internal static class ThreadWrites
{
    public const int Tries = 3;

    public static async Task SaveAsync(ICommentRepository comments, Action reapply, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await comments.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (ConflictException) when (attempt < Tries)
            {
                reapply();
            }
        }
    }
}

/// <summary>
/// Replies in a thread (C19.5; Comment level or more). A reply to a resolved thread reopens it. <see cref="ViaAgent"/>: the
/// agent writing it for the person (the tool layer's <c>reply</c>).
/// </summary>
public sealed record ReplyToThreadCommand(string Sub, string? WorkspaceSlug, Guid ThreadId, string? Body, string? ViaAgent = null) : IRequest<CommentView>;

public sealed class ReplyToThreadCommandValidator : AbstractValidator<ReplyToThreadCommand>
{
    public ReplyToThreadCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ThreadId).NotEmpty();
    }
}

public sealed class ReplyToThreadCommandHandler(
    IDocumentAccessResolver resolver,
    IUserRepository users,
    ICommentRepository comments,
    CommentViewBuilder views,
    CommentNotifier notifier,
    TimeProvider time) : IRequestHandler<ReplyToThreadCommand, CommentView>
{
    public async Task<CommentView> Handle(ReplyToThreadCommand request, CancellationToken cancellationToken)
    {
        var (caller, thread) = await CollaborationAccess.RequireThreadAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.ThreadId, DocumentAccessLevel.Comment, cancellationToken);
        var body = CommentBody.Parse(request.Body);
        var now = time.GetUtcNow().UtcDateTime;
        var comment = thread.AddComment(caller.User.Id, body.Body, now, request.ViaAgent);
        var mentioned = await CollaborationAccess.ReadersAsync(resolver, users, body.UserIds, thread.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
        comment.SetMentions(mentioned.Keys);
        await ThreadWrites.SaveAsync(comments, () => thread.RecordReply(now), cancellationToken);

        await notifier.RepliedAsync(caller, thread, comment, mentioned.Keys.ToList(), cancellationToken);
        return await views.CommentAsync(caller, comment, cancellationToken);
    }
}

/// <summary>Changes a comment's text: only its author, while they may still comment. A deleted comment can't be edited (409).</summary>
public sealed record EditCommentCommand(string Sub, string? WorkspaceSlug, Guid CommentId, string? Body) : IRequest<CommentView>;

public sealed class EditCommentCommandValidator : AbstractValidator<EditCommentCommand>
{
    public EditCommentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.CommentId).NotEmpty();
    }
}

public sealed class EditCommentCommandHandler(
    IDocumentAccessResolver resolver,
    IUserRepository users,
    ICommentRepository comments,
    CommentViewBuilder views,
    CommentNotifier notifier,
    TimeProvider time) : IRequestHandler<EditCommentCommand, CommentView>
{
    public async Task<CommentView> Handle(EditCommentCommand request, CancellationToken cancellationToken)
    {
        var (caller, thread, comment) = await CollaborationAccess.RequireCommentAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.CommentId, DocumentAccessLevel.Comment, cancellationToken);
        if (comment.AuthorUserId != caller.User.Id)
            throw new RuleException(403, "Only its author can change a comment.");
        if (comment.IsDeleted)
            throw new ConflictException("This comment was deleted.");
        var body = CommentBody.Parse(request.Body);
        var mentioned = await CollaborationAccess.ReadersAsync(resolver, users, body.UserIds, thread.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
        comment.Edit(body.Body, time.GetUtcNow().UtcDateTime);
        var added = comment.SetMentions(mentioned.Keys);
        await comments.SaveChangesAsync(cancellationToken);

        await notifier.MentionedAsync(caller, thread, comment, added, cancellationToken);
        return await views.CommentAsync(caller, comment, cancellationToken);
    }
}

/// <summary>
/// Deletes a comment: its author, or someone who can edit. Its body is cleared and it stays in its thread as "Comment
/// deleted". Deleting it again is a no-op.
/// </summary>
public sealed record DeleteCommentCommand(string Sub, string? WorkspaceSlug, Guid CommentId) : IRequest;

public sealed class DeleteCommentCommandValidator : AbstractValidator<DeleteCommentCommand>
{
    public DeleteCommentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.CommentId).NotEmpty();
    }
}

public sealed class DeleteCommentCommandHandler(IDocumentAccessResolver resolver, ICommentRepository comments, TimeProvider time)
    : IRequestHandler<DeleteCommentCommand>
{
    public async Task Handle(DeleteCommentCommand request, CancellationToken cancellationToken)
    {
        var (caller, _, comment) = await CollaborationAccess.RequireCommentAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.CommentId, DocumentAccessLevel.Comment, cancellationToken);
        if (comment.AuthorUserId != caller.User.Id && caller.Level != DocumentAccessLevel.Edit)
            throw new RuleException(403, "Only its author, or someone who can edit the document, can delete a comment.");
        comment.Delete(time.GetUtcNow().UtcDateTime);
        await comments.SaveChangesAsync(cancellationToken);
        await comments.RemoveReactionsAsync(comment.Id, cancellationToken);
    }
}

/// <summary>
/// Resolves a thread (its author or its assignee, while they may comment, or someone who can edit) or reopens one
/// (Comment level or more). Resolving a resolved thread, or reopening an open one, changes nothing.
/// </summary>
public sealed record SetThreadStatusCommand(string Sub, string? WorkspaceSlug, Guid ThreadId, CommentThreadStatus Status)
    : IRequest<CommentThreadView>;

public sealed class SetThreadStatusCommandValidator : AbstractValidator<SetThreadStatusCommand>
{
    public SetThreadStatusCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ThreadId).NotEmpty();
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class SetThreadStatusCommandHandler(
    IDocumentAccessResolver resolver,
    ICommentRepository comments,
    CommentViewBuilder views,
    TimeProvider time) : IRequestHandler<SetThreadStatusCommand, CommentThreadView>
{
    public async Task<CommentThreadView> Handle(SetThreadStatusCommand request, CancellationToken cancellationToken)
    {
        var (caller, thread) = await CollaborationAccess.RequireThreadAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.ThreadId, DocumentAccessLevel.Comment, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        if (request.Status == CommentThreadStatus.Resolved)
        {
            if (!CommentViewBuilder.CanResolve(caller, thread))
                throw new RuleException(403, "Only the thread's author, the person it's assigned to, or someone who can edit the document can resolve it.");
            if (thread.Resolve(caller.User.Id, now))
                await ThreadWrites.SaveAsync(comments, () => thread.Resolve(caller.User.Id, now), cancellationToken);
        }
        else if (thread.Reopen(now))
            await ThreadWrites.SaveAsync(comments, () => thread.Reopen(now), cancellationToken);
        return await views.ThreadAsync(caller, thread, cancellationToken);
    }
}

/// <summary>
/// Deletes a thread with its comments: its author while nobody else has replied, or someone who can edit. The collab
/// service removes its marks first (502 <c>collab-unavailable</c>, and the thread stays, when it can't be reached).
/// </summary>
public sealed record DeleteThreadCommand(string Sub, string? WorkspaceSlug, Guid ThreadId) : IRequest;

public sealed class DeleteThreadCommandValidator : AbstractValidator<DeleteThreadCommand>
{
    public DeleteThreadCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ThreadId).NotEmpty();
    }
}

public sealed class DeleteThreadCommandHandler(
    IDocumentAccessResolver resolver,
    ICommentRepository comments,
    INotificationRepository notifications,
    ICollabClient collab,
    ILogger<DeleteThreadCommandHandler> logger) : IRequestHandler<DeleteThreadCommand>
{
    public async Task Handle(DeleteThreadCommand request, CancellationToken cancellationToken)
    {
        var (caller, thread) = await CollaborationAccess.RequireThreadAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.ThreadId, DocumentAccessLevel.Comment, cancellationToken);
        var mayDelete = caller.Level == DocumentAccessLevel.Edit || (thread.CreatedByUserId == caller.User.Id && !thread.HasRepliesFromOthers);
        if (!mayDelete)
            throw new RuleException(403, thread.CreatedByUserId == caller.User.Id
                ? "Others replied in this thread: resolve it instead, or ask someone who can edit the document to delete it."
                : "Only the thread's author, or someone who can edit the document, can delete it.");

        if (thread.IsAnchored)
        {
            try
            {
                await CollabCalls.RetryAsync(ct => collab.RemoveCommentAsync(thread.DocumentId, thread.Id, ct), cancellationToken);
            }
            catch (CollabRequestException refusal) when (refusal.Kind == CollabErrorKind.NotFound)
            {
                // The collab service has no content for the document: no marks to remove.
            }
            catch (CollabRequestException refusal)
            {
                throw refusal.ToProblem();
            }
        }
        comments.RemoveThread(thread);
        await comments.SaveChangesAsync(cancellationToken);
        await notifications.DeleteByThreadAsync(thread.Id, cancellationToken);
        logger.LogInformation("Deleted comment thread {ThreadId} of document {DocumentId}", thread.Id, thread.DocumentId);
    }
}
