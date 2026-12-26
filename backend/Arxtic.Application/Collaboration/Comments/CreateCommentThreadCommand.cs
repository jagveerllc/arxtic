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

/// <summary>A point in a block, as the editor computes it with doc-core (C19.2).</summary>
public sealed record TextPointRequest(string Block, int Offset);

/// <summary>The range to comment on and the text the editor saw there.</summary>
public sealed record CommentAnchorRequest(TextPointRequest Start, TextPointRequest End, string Quote);

/// <summary>
/// Starts a thread (CONTRACTS C19.5), Comment level or more. With an anchor, the collab service marks the range:
/// the thread row is saved first, then marked (a 503 is sent again with the same thread id); text that changed under
/// the anchor removes the row and answers 409 <c>anchor-moved</c>, and a collab service that can't be reached removes
/// it and answers 502 <c>collab-unavailable</c>. Without one it is a document-level thread. <see cref="SuggestionId"/>
/// ties it to one of the document's suggestions. <see cref="WorkspaceSlug"/> is null on the <c>/api/shared</c> route.
/// <see cref="ViaAgent"/>: the agent writing it for the person (the tool layer's <c>comment</c>); never from the API.
/// </summary>
public sealed record CreateCommentThreadCommand(
    string Sub, string? WorkspaceSlug, Guid DocumentId, CommentAnchorRequest? Anchor, Guid? SuggestionId, string? Body,
    string? ViaAgent = null)
    : IRequest<CommentThreadView>
{
    /// <summary>The longest quote a request may carry (a range is at most 10,000 inline units, C19.2).</summary>
    public const int MaxQuoteLength = 20_000;
}

public sealed class CreateCommentThreadCommandValidator : AbstractValidator<CreateCommentThreadCommand>
{
    public CreateCommentThreadCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        When(x => x.Anchor is not null, () =>
        {
            RuleFor(x => x.Anchor!.Start).Must(ValidPoint).WithMessage("anchor.start needs a block id and an offset of 0 or more.");
            RuleFor(x => x.Anchor!.End).Must(ValidPoint).WithMessage("anchor.end needs a block id and an offset of 0 or more.");
            RuleFor(x => x.Anchor!.Quote).NotEmpty().MaximumLength(CreateCommentThreadCommand.MaxQuoteLength);
        });
    }

    private static bool ValidPoint(TextPointRequest? point) =>
        point is not null && !string.IsNullOrWhiteSpace(point.Block) && point.Block.Length <= 100 && point.Offset >= 0;
}

public sealed class CreateCommentThreadCommandHandler(
    IDocumentAccessResolver resolver,
    IUserRepository users,
    ICommentRepository comments,
    ISuggestionRepository suggestions,
    ICollabClient collab,
    CommentViewBuilder views,
    CommentNotifier notifier,
    TimeProvider time,
    ILogger<CreateCommentThreadCommandHandler> logger) : IRequestHandler<CreateCommentThreadCommand, CommentThreadView>
{
    public async Task<CommentThreadView> Handle(CreateCommentThreadCommand request, CancellationToken cancellationToken)
    {
        var caller = await CollaborationAccess.RequireAsync(
            resolver, request.Sub, request.WorkspaceSlug, request.DocumentId, DocumentAccessLevel.Comment, cancellationToken);
        var body = CommentBody.Parse(request.Body);
        if (request.SuggestionId is { } suggestionId
            && (await suggestions.GetByIdAsync(suggestionId, cancellationToken))?.DocumentId != caller.Document.Id)
            throw new RuleException(404, "Suggestion not found.");

        var now = time.GetUtcNow().UtcDateTime;
        var thread = CommentThread.Start(Guid.NewGuid(), caller.Workspace.Id, caller.Document.Id, caller.User.Id,
            anchored: request.Anchor is not null, request.Anchor?.Quote, request.SuggestionId, now);
        var comment = thread.AddComment(caller.User.Id, body.Body, now, request.ViaAgent);
        var mentioned = await CollaborationAccess.ReadersAsync(
            resolver, users, body.UserIds, caller.Document.Id, DocumentAccessLevel.Comment, cancellationToken);
        comment.SetMentions(mentioned.Keys);
        await comments.AddThreadAsync(thread, cancellationToken);
        await comments.SaveChangesAsync(cancellationToken);

        if (request.Anchor is { } anchor)
            await AnchorAsync(thread, anchor, cancellationToken);

        logger.LogInformation("Started comment thread {ThreadId} on document {DocumentId}", thread.Id, thread.DocumentId);
        await notifier.ThreadStartedAsync(caller, thread, comment, mentioned.Keys.ToList(), cancellationToken);
        return await views.ThreadAsync(caller, thread, cancellationToken);
    }

    private async Task AnchorAsync(CommentThread thread, CommentAnchorRequest anchor, CancellationToken cancellationToken)
    {
        CollabCommentResult marked;
        try
        {
            marked = await CollabCalls.RetryAsync(ct => collab.AddCommentAsync(thread.DocumentId, new CollabCommentAnchor(
                thread.Id, new CollabTextPoint(anchor.Start.Block, anchor.Start.Offset), new CollabTextPoint(anchor.End.Block, anchor.End.Offset),
                anchor.Quote), ct), cancellationToken);
        }
        catch (Exception ex) when (ex is CollabRequestException or CollabUnavailableException)
        {
            // Nothing was marked (or the collab service can't say): the thread goes.
            comments.RemoveThread(thread);
            await comments.SaveChangesAsync(CancellationToken.None);
            if (ex is CollabRequestException refusal)
            {
                logger.LogInformation("The collab service refused to anchor comment thread {ThreadId}: {Kind} {Reason}",
                    thread.Id, refusal.Kind, refusal.Reason);
                throw refusal switch
                {
                    { IsAnchorMoved: true } => new AnchorMovedException(),
                    { Kind: CollabErrorKind.InvalidRequest or CollabErrorKind.TooLargeToConvert } => new InvalidCommentException(
                        "A comment covers at most 50 blocks and 10,000 characters of one document; select less and retry."),
                    _ => refusal.ToProblem()
                };
            }
            throw;
        }

        thread.Anchor(marked.Blocks, marked.Quote, time.GetUtcNow().UtcDateTime);
        await comments.SaveChangesAsync(cancellationToken);
    }
}
