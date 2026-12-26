using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Restricts a document to the people and groups it is shared with and the workspace's Owners and Admins, or opens it to
/// the workspace again (CONTRACTS C16.9 <c>PUT documents/{id}/restricted</c>), for members who can edit it. Restricting it
/// keeps the caller and the person who made it at Edit, takes its live sections out of the inputs of other documents'
/// sections, and closes every connection to it (C16.7). Opening it keeps the shares.
/// </summary>
public sealed record SetRestrictedCommand(string Sub, string WorkspaceSlug, Guid DocumentId, bool Restricted) : IRequest<SharingView>;

public sealed class SetRestrictedCommandValidator : AbstractValidator<SetRestrictedCommand>
{
    public SetRestrictedCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class SetRestrictedCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    ILiveSectionRepository sections,
    DocumentRestriction restriction,
    SharingViewBuilder views,
    ShareRevocations revocations,
    LiveValues values,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<SetRestrictedCommand, SharingView>
{
    public async Task<SharingView> Handle(SetRestrictedCommand request, CancellationToken cancellationToken)
    {
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, cancellationToken);
        var document = caller.Document;
        var changed = document.Restricted != request.Restricted;
        if (changed)
            await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
            {
                if (request.Restricted)
                    await restriction.RestrictAsync(document, [caller.User.Id, document.CreatedByUserId], caller.User.Id, ct);
                else
                    document.SetRestricted(false);
                await sharing.SaveChangesAsync(ct);
            }, cancellationToken);

        if (request.Restricted)
        {
            // Also for a document that is restricted already: asking again finishes what a failed request left undone.
            await sections.RemoveReadersElsewhereAsync(document.Id, cancellationToken);
            await revocations.DisconnectEveryoneAsync(document.Id, time.GetUtcNow());
        }
        else if (changed)
            await values.CatchUpAsync(document.Id, cancellationToken);
        if (changed)
            await activity.RecordAsync(new ActivityEntry(
                caller.Workspace.Id, request.Restricted ? WorkspaceActions.DocumentRestricted : WorkspaceActions.DocumentOpened, caller.User.Id)
            {
                Target = ActivityTarget.Of(document)
            }, cancellationToken);
        return await views.ViewAsync(caller, cancellationToken);
    }
}

/// <summary>Makes a document restricted (CONTRACTS C16.9) without shutting out the people who work on it.</summary>
public sealed class DocumentRestriction(IDocumentSharingRepository sharing, IWorkspaceRepository workspaces, TimeProvider time)
{
    /// <summary>
    /// Restricts the document. Those of <paramref name="editors"/> who could edit it only because of their role get a share
    /// at Edit. Takes effect on the sharing repository's save.
    /// </summary>
    public async Task RestrictAsync(Document document, IEnumerable<Guid> editors, Guid byUserId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var userId in editors.Distinct())
        {
            var role = (await workspaces.GetMemberAsync(document.WorkspaceId, userId, cancellationToken))?.Role;
            if (role?.Allows(WorkspacePermission.EditContent) != true || role.Value.Allows(WorkspacePermission.ManageSettings))
                continue;
            if (await sharing.GetShareAsync(document.Id, userId, ShareSource.Direct, cancellationToken) is { } share)
                share.ChangeAccess(ShareAccess.Edit, now);
            else
                await sharing.AddShareAsync(DocumentShare.Direct(document, userId, ShareAccess.Edit, byUserId, now), cancellationToken);
        }
        document.SetRestricted(true);
    }
}
