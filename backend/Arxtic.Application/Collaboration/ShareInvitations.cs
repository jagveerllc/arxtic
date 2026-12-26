using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using MediatR.Pipeline;

namespace Arxtic.Application.Collaboration;

/// <summary>
/// <c>ShareInvitation</c> (CONTRACTS C23.1): after <see cref="CreateShareCommand"/> shares a document with a person
/// directly, they are told, as shared by the caller (View level is enough); redeeming a link tells nobody. Sharing again
/// at another level refreshes their unread one. A MediatR post-processor, so the sharing handler stays as it is; it runs
/// only after the share was saved.
/// </summary>
public sealed class ShareInvitations(
    IDocumentRepository documents,
    IUserRepository users,
    IDocumentAccessResolver resolver,
    NotificationSender sender) : IRequestPostProcessor<CreateShareCommand, DocumentShareView>
{
    public async Task Process(CreateShareCommand request, DocumentShareView response, CancellationToken cancellationToken)
    {
        if (response.Source != ShareSource.Direct || await documents.GetByIdAsync(request.DocumentId, cancellationToken) is not { } document)
            return;
        var to = response.User.Id;
        var readers = await CollaborationAccess.ReadersAsync(resolver, users, [to], document.Id, DocumentAccessLevel.View, cancellationToken);
        if (!readers.ContainsKey(to))
            return;
        var by = await users.GetBySubAsync(request.Sub, cancellationToken);
        var name = by is null ? "Someone" : UserRef.From(by).Name;
        await sender.TrySendAsync([new NotificationDraft(document.WorkspaceId, to, NotificationKind.ShareInvitation,
            NotificationSubject.Document(document.Id), $"{name} shared {document.Title} with you",
            ShareInvitationText.For(response.Access), ActorUserId: by?.Id)],
            cancellationToken);
    }
}

internal static class ShareInvitationText
{
    public static string For(ShareAccess access) => access switch
    {
        ShareAccess.Edit => "You can edit it.",
        ShareAccess.Suggest => "You can comment on it and suggest changes.",
        ShareAccess.Comment => "You can view and comment on it.",
        _ => "You can view it."
    };
}
