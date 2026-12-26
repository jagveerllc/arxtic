using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.Collaboration;
using Arxtic.Domain.Users;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>
/// Adds (<see cref="On"/>) or takes away the caller's reaction to a comment (CONTRACTS C19.8): Comment level or more.
/// Adding one twice, or taking away one that isn't there, changes nothing. A deleted comment takes none (409).
/// Reactions notify nobody.
/// </summary>
public sealed record SetCommentReactionCommand(string Sub, string? WorkspaceSlug, Guid CommentId, string? Reaction, bool On) : IRequest<CommentView>;

public sealed class SetCommentReactionCommandValidator : AbstractValidator<SetCommentReactionCommand>
{
    public SetCommentReactionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.CommentId).NotEmpty();
        RuleFor(x => x.Reaction).Must(CommentReactions.IsKnown)
            .WithMessage($"A reaction is one of: {string.Join(", ", CommentReactions.All.Select(r => r.Key))}.");
    }
}

public sealed class SetCommentReactionCommandHandler(
    IDocumentAccessResolver resolver,
    ICommentRepository comments,
    CommentViewBuilder views,
    TimeProvider time) : IRequestHandler<SetCommentReactionCommand, CommentView>
{
    public async Task<CommentView> Handle(SetCommentReactionCommand request, CancellationToken cancellationToken)
    {
        var (caller, _, comment) = await CollaborationAccess.RequireCommentAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.CommentId, DocumentAccessLevel.Comment, cancellationToken);
        if (comment.IsDeleted)
            throw new ConflictException("This comment was deleted.");
        var reaction = request.Reaction!;
        if (request.On)
            await comments.TryAddReactionAsync(new CommentReaction(comment.Id, caller.User.Id, reaction, time.GetUtcNow().UtcDateTime), cancellationToken);
        else
            await comments.RemoveReactionAsync(comment.Id, caller.User.Id, reaction, cancellationToken);
        return await views.CommentAsync(caller, comment, cancellationToken);
    }
}

/// <summary>
/// Assigns a thread to a person, or takes the assignment off (<see cref="AssigneeUserId"/> null): Comment level or
/// more (CONTRACTS C19.8). The assignee must be able to comment on the document now (422 <c>invalid-comment</c>
/// otherwise, the same answer for someone who doesn't exist). Assigning a resolved thread opens it again; the assignee
/// is told (<c>CommentAssigned</c>) unless they assigned it to themselves.
/// </summary>
public sealed record AssignThreadCommand(string Sub, string? WorkspaceSlug, Guid ThreadId, Guid? AssigneeUserId) : IRequest<CommentThreadView>;

public sealed class AssignThreadCommandValidator : AbstractValidator<AssignThreadCommand>
{
    public AssignThreadCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ThreadId).NotEmpty();
        RuleFor(x => x.AssigneeUserId).NotEqual(Guid.Empty);
    }
}

public sealed class AssignThreadCommandHandler(
    IDocumentAccessResolver resolver,
    IUserRepository users,
    ICommentRepository comments,
    CommentViewBuilder views,
    CommentNotifier notifier,
    TimeProvider time) : IRequestHandler<AssignThreadCommand, CommentThreadView>
{
    public async Task<CommentThreadView> Handle(AssignThreadCommand request, CancellationToken cancellationToken)
    {
        var (caller, thread) = await CollaborationAccess.RequireThreadAsync(
            resolver, comments, request.Sub, request.WorkspaceSlug, request.ThreadId, DocumentAccessLevel.Comment, cancellationToken);
        if (request.AssigneeUserId is { } assignee && assignee != caller.User.Id)
        {
            var readers = await CollaborationAccess.ReadersAsync(resolver, users, [assignee], thread.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
            if (!readers.ContainsKey(assignee))
                throw new InvalidCommentException("A thread can only be assigned to someone who can comment on the document.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (thread.Assign(request.AssigneeUserId, caller.User.Id, now))
        {
            await ThreadWrites.SaveAsync(comments, () => thread.Assign(request.AssigneeUserId, caller.User.Id, now), cancellationToken);
            if (request.AssigneeUserId is { } to && to != caller.User.Id)
                await notifier.AssignedAsync(caller, thread, to, cancellationToken);
        }
        return await views.ThreadAsync(caller, thread, cancellationToken);
    }
}
