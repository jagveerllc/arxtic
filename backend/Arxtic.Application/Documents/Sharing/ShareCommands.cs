using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Shares a document with a person (CONTRACTS C16.3 <c>POST documents/{id}/shares</c>), for members who can edit it.
/// Sharing again changes the Direct share's level. Refused: a level the person can't have (422
/// <c>share-level-not-allowed</c>), one their role already gives (422 <c>share-not-needed</c>), a document
/// in the trash (409 <c>document-in-trash</c>), and a new guest past the workspace's <c>guests</c> limit (402). A
/// lowered share closes the person's connections (C16.7).
/// </summary>
public sealed record CreateShareCommand(string Sub, string WorkspaceSlug, Guid DocumentId, Guid UserId, DocumentAccessLevel Access)
    : IRequest<DocumentShareView>;

public sealed class CreateShareCommandValidator : AbstractValidator<CreateShareCommand>
{
    public CreateShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class CreateShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    IUserRepository users,
    IWorkspaceRepository workspaces,
    SharingGuests guests,
    SharingViewBuilder views,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<CreateShareCommand, DocumentShareView>
{
    public async Task<DocumentShareView> Handle(CreateShareCommand request, CancellationToken cancellationToken)
    {
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, cancellationToken);
        var document = caller.Document;

        var target = await users.GetByIdAsync(request.UserId, cancellationToken) ?? throw new RuleException(404, "User not found.");
        var role = (await workspaces.GetMemberAsync(caller.Workspace.Id, target.Id, cancellationToken))?.Role;
        var access = ShareRules.PersonAccessOf(request.Access, role, document);
        if (DocumentAccess.RoleGives(role, document, access))
            throw new ShareNotNeededException();

        DocumentShare? share = null;
        ShareAccess? previous = null;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            share = await sharing.GetShareAsync(document.Id, target.Id, ShareSource.Direct, ct);
            previous = share?.Access;
            if (share is null)
            {
                await guests.RequireRoomForAsync(caller.Workspace, target.Id, role is not null, now, ct);
                share = DocumentShare.Direct(document, target.Id, access, caller.User.Id, now);
                await sharing.AddShareAsync(share, ct);
            }
            else
                share.ChangeAccess(access, now);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        if (previous > access)
            await revocations.DisconnectUserAsync(document.Id, target.Id, time.GetUtcNow());
        if (previous != access)
            await activity.RecordAsync(new ActivityEntry(
                caller.Workspace.Id, previous is null ? WorkspaceActions.ShareAdded : WorkspaceActions.ShareChanged, caller.User.Id)
            {
                PersonUserId = target.Id,
                Target = ActivityTarget.Of(document),
                From = previous?.ToString(),
                To = access.ToString()
            }, cancellationToken);
        return await views.ShareViewAsync(share!, role is not null, cancellationToken);
    }
}

/// <summary>
/// Changes a share's level (C16.3 <c>PUT document-shares/{shareId}</c>), for members who can edit its document. A level
/// the person can't have is 422 <c>share-level-not-allowed</c>; a document in the trash is 409. Lowering it closes the
/// person's connections (C16.7). A share a group gave is 404: its group share changes it (C16.8).
/// </summary>
public sealed record UpdateShareCommand(string Sub, string WorkspaceSlug, Guid ShareId, DocumentAccessLevel Access) : IRequest<DocumentShareView>;

public sealed class UpdateShareCommandValidator : AbstractValidator<UpdateShareCommand>
{
    public UpdateShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ShareId).NotEmpty();
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class UpdateShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    IWorkspaceRepository workspaces,
    SharingViewBuilder views,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<UpdateShareCommand, DocumentShareView>
{
    public async Task<DocumentShareView> Handle(UpdateShareCommand request, CancellationToken cancellationToken)
    {
        var share = await ShareRules.PersonShareAsync(sharing, request.ShareId, cancellationToken);
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, share.DocumentId, cancellationToken);
        var role = (await workspaces.GetMemberAsync(caller.Workspace.Id, share.UserId, cancellationToken))?.Role;
        var access = ShareRules.PersonAccessOf(request.Access, role, caller.Document);

        var previous = share.Access;
        share.ChangeAccess(access, time.GetUtcNow().UtcDateTime);
        await sharing.SaveChangesAsync(cancellationToken);
        if (previous > access)
            await revocations.DisconnectUserAsync(share.DocumentId, share.UserId, time.GetUtcNow());
        if (previous != access)
            await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.ShareChanged, caller.User.Id)
            {
                PersonUserId = share.UserId,
                Target = ActivityTarget.Of(caller.Document),
                From = previous.ToString(),
                To = access.ToString()
            }, cancellationToken);

        return await views.ShareViewAsync(share, role is not null, cancellationToken);
    }
}

/// <summary>
/// Removes a share (C16.3 <c>DELETE document-shares/{shareId}</c>), for members who can edit its document, and closes
/// the person's connections (C16.7). Taking access away works in the trash too. A share a group gave is 404: take the
/// person out of the group, or stop sharing with the group (C16.8).
/// </summary>
public sealed record DeleteShareCommand(string Sub, string WorkspaceSlug, Guid ShareId) : IRequest;

public sealed class DeleteShareCommandValidator : AbstractValidator<DeleteShareCommand>
{
    public DeleteShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ShareId).NotEmpty();
    }
}

public sealed class DeleteShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<DeleteShareCommand>
{
    public async Task Handle(DeleteShareCommand request, CancellationToken cancellationToken)
    {
        var share = await ShareRules.PersonShareAsync(sharing, request.ShareId, cancellationToken);
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, share.DocumentId, WorkspacePermission.EditContent, cancellationToken);

        sharing.RemoveShare(share);
        await sharing.SaveChangesAsync(cancellationToken);
        await revocations.DisconnectUserAsync(share.DocumentId, share.UserId, time.GetUtcNow());
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.ShareRemoved, caller.User.Id)
        {
            PersonUserId = share.UserId,
            Target = ActivityTarget.Of(caller.Document),
            From = share.Access.ToString()
        }, cancellationToken);
    }
}

/// <summary>Rules every sharing change follows (C16.5).</summary>
public static class ShareRules
{
    /// <summary>
    /// The caller may change who the document is shared with: a member whose role edits content, and the document
    /// isn't in the trash (409 <c>document-in-trash</c>).
    /// </summary>
    public static async Task<DocumentCaller> RequireManageAsync(
        IDocumentAccessResolver documentAccess, string sub, string slug, Guid documentId, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, sub, slug, documentId, WorkspacePermission.EditContent, cancellationToken);
        if (caller.Document.IsTrashed)
            throw new DocumentInTrashException();
        return caller;
    }

    /// <summary>
    /// A share given to a person or written by the link. A Group share is 404 here: it changes only through its group
    /// share (C16.8).
    /// </summary>
    public static async Task<DocumentShare> PersonShareAsync(IDocumentSharingRepository sharing, Guid shareId, CancellationToken cancellationToken) =>
        await sharing.GetShareAsync(shareId, cancellationToken) is { Source: not ShareSource.Group } share
            ? share
            : throw new RuleException(404, "Share not found.");

    /// <summary>
    /// The level of a share with a person (C16.1). Edit only on a restricted document, for a member whose role edits content.
    /// </summary>
    public static ShareAccess PersonAccessOf(DocumentAccessLevel level, WorkspaceRole? role, Document document) =>
        level == DocumentAccessLevel.Edit && role?.Allows(WorkspacePermission.EditContent) != true
            ? throw new ShareLevelNotAllowedException("Only members who can edit in this workspace can get Edit. Give Suggest instead.")
            : GroupAccessOf(level, document);

    /// <summary>
    /// The level of a share with a group (C16.8). Edit only on a restricted document; it gives guests and Viewers Suggest.
    /// </summary>
    public static ShareAccess GroupAccessOf(DocumentAccessLevel level, Document document) =>
        level == DocumentAccessLevel.Edit && !document.Restricted
            ? throw new ShareLevelNotAllowedException("Every member who can edit in this workspace can already edit this document.")
            : AccessOf(level);

    /// <summary>The Signed link's level: never Edit.</summary>
    public static ShareAccess LinkAccessOf(DocumentAccessLevel level) =>
        level == DocumentAccessLevel.Edit
            ? throw new ShareLevelNotAllowedException("A link gives View, Comment or Suggest. Share with people or groups to let them edit.")
            : AccessOf(level);

    private static ShareAccess AccessOf(DocumentAccessLevel level) => level switch
    {
        DocumentAccessLevel.Edit => ShareAccess.Edit,
        DocumentAccessLevel.Suggest => ShareAccess.Suggest,
        DocumentAccessLevel.Comment => ShareAccess.Comment,
        _ => ShareAccess.View
    };

    /// <summary>An expiry in range (C16.5 <c>invalid-expiry</c>), as UTC.</summary>
    public static DateTime? ValidExpiry(DateTimeOffset? expiresAt, DateTime now)
    {
        try
        {
            return DocumentLink.ValidExpiry(expiresAt?.UtcDateTime, now);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidExpiryException();
        }
    }
}
