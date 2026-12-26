using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Accounts.Client;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Shares a document with an email address (CONTRACTS C16.10 <c>POST documents/{id}/invitations</c>), for members who can
/// edit it. Accounts sends the email; <see cref="SentInvitationView.Sent"/> is false when none went out, and the caller
/// passes the link on. Inviting the address again changes the level, starts the 30 days over and sends another email.
/// </summary>
public sealed record InviteByEmailCommand(string Sub, string WorkspaceSlug, Guid DocumentId, string Address, DocumentAccessLevel Access)
    : IRequest<SentInvitationView>;

public sealed class InviteByEmailCommandValidator : AbstractValidator<InviteByEmailCommand>
{
    public InviteByEmailCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Address).NotEmpty().EmailAddress().MaximumLength(DocumentInvitation.AddressMaxLength);
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class InviteByEmailCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    SharingGuests guests,
    EmailClient email,
    IOptions<AppOptions> app,
    IWorkspaceActivityLog activity,
    TimeProvider time,
    ILogger<InviteByEmailCommandHandler> logger) : IRequestHandler<InviteByEmailCommand, SentInvitationView>
{
    public async Task<SentInvitationView> Handle(InviteByEmailCommand request, CancellationToken cancellationToken)
    {
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, cancellationToken);
        var document = caller.Document;
        var access = ShareRules.PersonAccessOf(request.Access, role: null, document);
        var address = DocumentInvitation.Normalize(request.Address);

        DocumentInvitation invitation = null!;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            await guests.RequireRoomForAsync(caller.Workspace, null, isMember: false, now, ct);
            var open = await sharing.ListInvitationsAsync(document.Id, now, ct);
            if (await sharing.GetInvitationAsync(document.Id, address, ct) is { } earlier)
            {
                invitation = earlier;
                invitation.Renew(access, caller.User.Id, now);
            }
            else if (open.Count >= DocumentInvitation.MaxPerDocument)
                throw new RuleException(409, $"This document has {DocumentInvitation.MaxPerDocument} open invitations. Remove one, or share it by link.");
            else
            {
                invitation = new DocumentInvitation(document, address, access, caller.User.Id, now);
                await sharing.AddInvitationAsync(invitation, ct);
            }
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.InvitationSent, caller.User.Id)
        {
            Target = ActivityTarget.Of(document),
            To = access.ToString()
        }, cancellationToken);
        var url = app.Value.BuildUrl(SharingUrls.Invitation(document.Id));
        return new SentInvitationView(invitation.Id, invitation.Address, invitation.Access, invitation.ExpiresAt, url,
            await SendAsync(invitation, document.Title, request.Sub, url, cancellationToken));
    }

    /// <summary>The address stays out of the log: only the invitation has it.</summary>
    private async Task<bool> SendAsync(DocumentInvitation invitation, string title, string sub, string url, CancellationToken cancellationToken)
    {
        try
        {
            return await email.InviteAsync(new AppInvitation(sub, invitation.Address, title, url,
                $"invitation-{invitation.Id}-{new DateTimeOffset(invitation.CreatedAt).ToUnixTimeMilliseconds()}"), cancellationToken);
        }
        catch (Exception error) when (error is AccountsUnavailableException or ProblemException)
        {
            logger.LogWarning("The email of invitation {InvitationId} wasn't sent ({Reason}); its sender gets the link to pass on",
                invitation.Id, error is ProblemException problem ? problem.Code : error.GetType().Name);
            return false;
        }
    }
}

/// <summary>
/// Withdraws an open invitation (C16.10 <c>DELETE document-invitations/{invitationId}</c>), for members who can edit its
/// document, also in the trash.
/// </summary>
public sealed record WithdrawInvitationCommand(string Sub, string WorkspaceSlug, Guid InvitationId) : IRequest;

public sealed class WithdrawInvitationCommandValidator : AbstractValidator<WithdrawInvitationCommand>
{
    public WithdrawInvitationCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.InvitationId).NotEmpty();
    }
}

public sealed class WithdrawInvitationCommandHandler(
    IDocumentAccessResolver documentAccess, IDocumentSharingRepository sharing, IWorkspaceActivityLog activity)
    : IRequestHandler<WithdrawInvitationCommand>
{
    public async Task Handle(WithdrawInvitationCommand request, CancellationToken cancellationToken)
    {
        var invitation = await sharing.GetInvitationAsync(request.InvitationId, cancellationToken)
            ?? throw new RuleException(404, "Invitation not found.");
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, invitation.DocumentId, WorkspacePermission.EditContent, cancellationToken);

        sharing.RemoveInvitation(invitation);
        await sharing.SaveChangesAsync(cancellationToken);
        await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.InvitationWithdrawn, caller.User.Id)
        {
            Target = ActivityTarget.Of(caller.Document),
            From = invitation.Access.ToString()
        }, cancellationToken);
    }
}

/// <summary>
/// Accepts the invitation to a document that went to the caller's verified address (C16.10
/// <c>POST /api/shared/documents/{id}/accept-invitation</c>): it becomes a Direct share from whoever sent it, unless the
/// caller's role already gives as much, and is gone. Answers where the document opens, also for someone who can open it
/// anyway, so the link in the email keeps working. For everyone else, one answer: 404 <c>link-not-found</c>. A new guest
/// past the workspace's <c>guests</c> limit is 402.
/// </summary>
public sealed record AcceptInvitationCommand(string Sub, Guid DocumentId) : IRequest<LinkRedemptionView>;

public sealed class AcceptInvitationCommandValidator : AbstractValidator<AcceptInvitationCommand>
{
    public AcceptInvitationCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class AcceptInvitationCommandHandler(
    SharedDocumentOpener opener,
    IDocumentSharingRepository sharing,
    IUserRepository users,
    IWorkspaceRepository workspaces,
    SharingGuests guests,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<AcceptInvitationCommand, LinkRedemptionView>
{
    public async Task<LinkRedemptionView> Handle(AcceptInvitationCommand request, CancellationToken cancellationToken)
    {
        var user = await users.RequireAsync(request.Sub, cancellationToken);
        var (document, workspace) = await opener.FindAsync(request.DocumentId, cancellationToken);

        if (user is { EmailVerified: true, Email: { } email })
        {
            var role = (await workspaces.GetMemberAsync(workspace.Id, user.Id, cancellationToken))?.Role;
            ShareAccess? gained = null;
            await sharing.ExecuteLockedAsync(workspace.Id, async ct =>
            {
                var now = time.GetUtcNow().UtcDateTime;
                gained = null;
                var invitation = await sharing.GetInvitationAsync(document.Id, DocumentInvitation.Normalize(email), ct);
                if (invitation is null || invitation.ExpiresAt <= now)
                    return;
                if (!DocumentAccess.RoleGives(role, document, invitation.Access))
                {
                    var share = await sharing.GetShareAsync(document.Id, user.Id, ShareSource.Direct, ct);
                    if (share is null)
                    {
                        await guests.RequireRoomForAsync(workspace, user.Id, role is not null, now, ct);
                        await sharing.AddShareAsync(DocumentShare.Direct(document, user.Id, invitation.Access, invitation.CreatedByUserId, now), ct);
                    }
                    else if (share.Access < invitation.Access)
                        share.ChangeAccess(invitation.Access, now);
                }
                sharing.RemoveInvitation(invitation);
                await sharing.SaveChangesAsync(ct);
                gained = invitation.Access;
            }, cancellationToken);

            if (gained is { } level)
                await activity.RecordAsync(new ActivityEntry(workspace.Id, WorkspaceActions.InvitationAccepted, user.Id)
                {
                    PersonUserId = user.Id,
                    Target = ActivityTarget.Of(document),
                    To = level.ToString()
                }, cancellationToken);
        }

        return await opener.OpenAsync(request.Sub, document.Id, workspace, cancellationToken);
    }
}
