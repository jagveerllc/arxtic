using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Documents.Sharing.Groups;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR.Pipeline;

namespace Arxtic.Application.Collaboration;

/// <summary>
/// <c>ShareInvitation</c> (CONTRACTS C23.1, C16.8) for a share with a group: after <see cref="CreateGroupShareCommand"/>
/// the people in the group whom it gives something are told, as shared by the caller. Members whose role gives them as
/// much, and the caller, aren't. Sharing again at another level refreshes
/// their unread one; joining a group later tells nobody. A MediatR post-processor, like <see cref="ShareInvitations"/>.
/// </summary>
public sealed class GroupShareInvitations(
    IDocumentRepository documents,
    IShareGroupRepository groups,
    IUserRepository users,
    IDocumentAccessResolver resolver,
    NotificationSender sender) : IRequestPostProcessor<CreateGroupShareCommand, DocumentGroupShareView>
{
    public async Task Process(CreateGroupShareCommand request, DocumentGroupShareView response, CancellationToken cancellationToken)
    {
        if (await documents.GetByIdAsync(request.DocumentId, cancellationToken) is not { } document)
            return;
        var by = await users.GetBySubAsync(request.Sub, cancellationToken);
        var people = (await groups.ListMembersAsync(response.Group.Id, cancellationToken))
            .Select(m => m.UserId)
            .Where(id => id != by?.Id)
            .ToList();
        var readers = await CollaborationAccess.ReadersAsync(resolver, users, people, document.Id, DocumentAccessLevel.View, cancellationToken);
        var told = readers.Values
            .Where(r => !DocumentAccess.RoleGives(r.Role, document, response.Access))
            .Select(r => r.User.Id)
            .ToList();
        if (told.Count == 0)
            return;
        var name = by is null ? "Someone" : UserRef.From(by).Name;
        await sender.TrySendAsync(
            told.Select(to => new NotificationDraft(document.WorkspaceId, to, NotificationKind.ShareInvitation,
                NotificationSubject.Document(document.Id), $"{name} shared {document.Title} with you",
                $"Through the group {response.Group.Name}. {ShareInvitationText.For(response.Access)}", ActorUserId: by?.Id)).ToList(),
            cancellationToken);
    }
}
