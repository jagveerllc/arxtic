using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Issues a collab token for a document the caller can see through the workspace (CONTRACTS C6, C17): <c>edit</c> for
/// Members and above, <c>comment</c> for a Viewer a share raised, <c>view</c> otherwise and for any document in the
/// trash. A <c>view</c> token names the reader document <c>view:&lt;id&gt;</c>. The editor fetches a new one on every
/// reconnect. Its issue time is taken before the access is read, so it never postdates the access it carries.
/// </summary>
public sealed record IssueCollabTokenCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<CollabTokenView>;

public sealed class IssueCollabTokenCommandValidator : AbstractValidator<IssueCollabTokenCommand>
{
    public IssueCollabTokenCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class IssueCollabTokenCommandHandler(
    IDocumentAccessResolver documentAccess,
    ICollabTokenIssuer tokens,
    TimeProvider time) : IRequestHandler<IssueCollabTokenCommand, CollabTokenView>
{
    public async Task<CollabTokenView> Handle(IssueCollabTokenCommand request, CancellationToken cancellationToken)
    {
        var requestedAt = time.GetUtcNow();
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);
        return CollabTokens.Issue(tokens, caller, requestedAt);
    }
}

/// <summary>
/// The same token from <c>/api/shared/documents/{id}/collab-token</c> (C17), for anyone with at least View: guests,
/// whose tokens carry <c>gst</c>, and members alike.
/// </summary>
public sealed record IssueSharedCollabTokenCommand(string Sub, Guid DocumentId) : IRequest<CollabTokenView>;

public sealed class IssueSharedCollabTokenCommandValidator : AbstractValidator<IssueSharedCollabTokenCommand>
{
    public IssueSharedCollabTokenCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class IssueSharedCollabTokenCommandHandler(
    IDocumentAccessResolver documentAccess,
    ICollabTokenIssuer tokens,
    TimeProvider time) : IRequestHandler<IssueSharedCollabTokenCommand, CollabTokenView>
{
    public async Task<CollabTokenView> Handle(IssueSharedCollabTokenCommand request, CancellationToken cancellationToken)
    {
        var requestedAt = time.GetUtcNow();
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        return CollabTokens.Issue(tokens, caller, requestedAt);
    }
}

public static class CollabTokens
{
    /// <summary>A token at the caller's level, issued as of <paramref name="requestedAt"/>.</summary>
    public static CollabTokenView Issue(ICollabTokenIssuer tokens, DocumentCaller caller, DateTimeOffset requestedAt)
    {
        var document = caller.Document;
        var issued = tokens.Issue(new CollabTokenSubject(
            caller.User.Id,
            document.Id,
            document.WorkspaceId,
            caller.Level,
            UserRef.From(caller.User).Name,
            requestedAt,
            caller.IsGuest));
        return new CollabTokenView(issued.Token, CollabTokenView.Path, CollabTokenView.DocumentNameFor(document.Id, caller.Level), issued.ExpiresAt);
    }
}
