using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Sharing.Groups;

/// <summary>
/// Shares a document with a group (CONTRACTS C16.8 <c>POST documents/{id}/group-shares</c>), for
/// members who can edit it; sharing again changes the level. Every member of the group gets a Group share. Refused like
/// a share with a person (C16.5): Edit on a document that isn't restricted is 422, a document in the trash 409, and new guests past the workspace's
/// <c>guests</c> limit 402. A lowered level closes the group's connections (C16.7).
/// </summary>
public sealed record CreateGroupShareCommand(string Sub, string WorkspaceSlug, Guid DocumentId, Guid GroupId, DocumentAccessLevel Access)
    : IRequest<DocumentGroupShareView>;

public sealed class CreateGroupShareCommandValidator : AbstractValidator<CreateGroupShareCommand>
{
    public CreateGroupShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class CreateGroupShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<CreateGroupShareCommand, DocumentGroupShareView>
{
    public async Task<DocumentGroupShareView> Handle(CreateGroupShareCommand request, CancellationToken cancellationToken)
    {
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, cancellationToken);
        var document = caller.Document;
        var access = ShareRules.GroupAccessOf(request.Access, document);
        var group = await groups.RequireAsync(caller.Workspace.Id, request.GroupId, cancellationToken);

        DocumentGroupShare? share = null;
        ShareAccess? previous = null;
        IReadOnlyList<Guid> holders = [];
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            share = await repository.GetShareAsync(document.Id, group.Id, ct);
            previous = share?.Access;
            if (share is null)
            {
                var members = (await repository.ListMembersAsync(group.Id, ct)).Select(m => m.UserId).ToList();
                await groups.RequireRoomForAsync(caller.Workspace, members, now, ct);
                share = new DocumentGroupShare(document, group, access, caller.User.Id, now);
                await repository.AddShareAsync(share, ct);
                await groups.AddSharesAsync(share, members, now, ct);
                holders = members;
            }
            else
                holders = await groups.ChangeAccessAsync(share, access, now, ct);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        if (previous > access)
            await revocations.DisconnectUsersAsync(document.Id, holders, time.GetUtcNow());
        if (previous != access)
            await activity.RecordAsync(new ActivityEntry(
                caller.Workspace.Id, previous is null ? WorkspaceActions.GroupShareAdded : WorkspaceActions.GroupShareChanged, caller.User.Id)
            {
                Target = ActivityTarget.Of(document),
                Subject = group.Name,
                From = previous?.ToString(),
                To = access.ToString()
            }, cancellationToken);
        return await groups.ShareViewAsync(share!, cancellationToken);
    }
}

/// <summary>
/// Changes a group share's level (C16.8 <c>PUT document-group-shares/{id}</c>), for members who can edit its document.
/// Edit is 422 unless it is restricted; a document in the trash is 409. Lowering it closes the group's connections (C16.7).
/// </summary>
public sealed record UpdateGroupShareCommand(string Sub, string WorkspaceSlug, Guid GroupShareId, DocumentAccessLevel Access)
    : IRequest<DocumentGroupShareView>;

public sealed class UpdateGroupShareCommandValidator : AbstractValidator<UpdateGroupShareCommand>
{
    public UpdateGroupShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupShareId).NotEmpty();
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class UpdateGroupShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<UpdateGroupShareCommand, DocumentGroupShareView>
{
    public async Task<DocumentGroupShareView> Handle(UpdateGroupShareCommand request, CancellationToken cancellationToken)
    {
        var share = await repository.GetShareAsync(request.GroupShareId, cancellationToken) ?? throw new RuleException(404, "Share not found.");
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, share.DocumentId, cancellationToken);
        var access = ShareRules.GroupAccessOf(request.Access, caller.Document);
        var group = await groups.RequireAsync(caller.Workspace.Id, share.GroupId, cancellationToken);

        var previous = share.Access;
        IReadOnlyList<Guid> holders = [];
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            holders = await groups.ChangeAccessAsync(share, access, time.GetUtcNow().UtcDateTime, ct);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        if (previous > access)
            await revocations.DisconnectUsersAsync(share.DocumentId, holders, time.GetUtcNow());
        if (previous != access)
            await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupShareChanged, caller.User.Id)
            {
                Target = ActivityTarget.Of(caller.Document),
                Subject = group.Name,
                From = previous.ToString(),
                To = access.ToString()
            }, cancellationToken);
        return await groups.ShareViewAsync(share, cancellationToken);
    }
}

/// <summary>
/// Stops sharing a document with a group (C16.8 <c>DELETE document-group-shares/{id}</c>), for members who can edit it:
/// the Group shares go and their holders are disconnected (C16.7). Works in the trash too.
/// </summary>
public sealed record DeleteGroupShareCommand(string Sub, string WorkspaceSlug, Guid GroupShareId) : IRequest;

public sealed class DeleteGroupShareCommandValidator : AbstractValidator<DeleteGroupShareCommand>
{
    public DeleteGroupShareCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.GroupShareId).NotEmpty();
    }
}

public sealed class DeleteGroupShareCommandHandler(
    IDocumentAccessResolver documentAccess,
    IShareGroupRepository repository,
    IDocumentSharingRepository sharing,
    GroupSharing groups,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<DeleteGroupShareCommand>
{
    public async Task Handle(DeleteGroupShareCommand request, CancellationToken cancellationToken)
    {
        var share = await repository.GetShareAsync(request.GroupShareId, cancellationToken) ?? throw new RuleException(404, "Share not found.");
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, share.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        var group = await groups.RequireAsync(caller.Workspace.Id, share.GroupId, cancellationToken);

        IReadOnlyList<Guid> holders = [];
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            holders = await groups.RemoveSharesAsync(share, ct);
            repository.RemoveShare(share);
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        await revocations.DisconnectUsersAsync(share.DocumentId, holders, time.GetUtcNow());
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.GroupShareRemoved, caller.User.Id)
        {
            Target = ActivityTarget.Of(caller.Document),
            Subject = group.Name,
            From = share.Access.ToString()
        }, cancellationToken);
    }
}
