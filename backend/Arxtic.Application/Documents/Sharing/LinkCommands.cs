using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.SignIn;
using MediatR;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Turns the Signed link on or changes it (CONTRACTS C16.3 <c>PUT documents/{id}/link</c>): signed-in people with it
/// can view or comment, until <see cref="ExpiresAt"/> (none when null). A document without a live link, or whose link
/// expired, gets a new one with a new token; <see cref="Rotate"/> replaces the token too. Replacing or lowering the
/// link takes back what it gave: rotating removes the old link's shares, and both close the connections of the people
/// holding them (C16.7).
/// </summary>
public sealed record SetLinkCommand(
    string Sub, string WorkspaceSlug, Guid DocumentId, DocumentAccessLevel Access, DateTimeOffset? ExpiresAt, bool Rotate) : IRequest<ShareLinkView>;

public sealed class SetLinkCommandValidator : AbstractValidator<SetLinkCommand>
{
    public SetLinkCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Access).IsInEnum();
    }
}

public sealed class SetLinkCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    SharingViewBuilder views,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<SetLinkCommand, ShareLinkView>
{
    public async Task<ShareLinkView> Handle(SetLinkCommand request, CancellationToken cancellationToken)
    {
        var caller = await ShareRules.RequireManageAsync(documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, cancellationToken);
        var document = caller.Document;
        var access = ShareRules.LinkAccessOf(request.Access);

        DocumentLink? link = null;
        IReadOnlyList<Guid> lostAccess = [];
        DateTimeOffset changedAt = default;
        // What the log records: a new link (a first one, a rotated or an expired one replaced), or a changed one.
        (ShareAccess Access, DateTime? ExpiresAt)? kept = null;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            changedAt = time.GetUtcNow();
            var now = changedAt.UtcDateTime;
            var expiresAt = ShareRules.ValidExpiry(request.ExpiresAt, now);
            link = await sharing.GetLiveLinkAsync(document.Id, LinkKind.Signed, ct);
            kept = null;
            if (link is not null && (request.Rotate || link.IsExpiredAt(now)))
            {
                lostAccess = await LinkRevocation.RevokeAsync(sharing, link, now, ct);
                link = null;
            }

            if (link is null)
            {
                var token = SecretTokens.Create(string.Empty);
                link = DocumentLink.Signed(document, token, SecretTokens.Hash(token), access, expiresAt, caller.User.Id, now);
                await sharing.AddLinkAsync(link, ct);
            }
            else
            {
                kept = (link.Access, link.ExpiresAt);
                if (link.Access > access)
                    lostAccess = await sharing.ListUserIdsByLinkAsync(link.Id, ct);
                link.Change(access, expiresAt, now);
            }
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        await revocations.DisconnectUsersAsync(document.Id, lostAccess, changedAt);
        if (kept is not { } before || before.Access != link!.Access || before.ExpiresAt != link.ExpiresAt)
            await activity.RecordAsync(new ActivityEntry(
                caller.Workspace.Id, kept is null ? WorkspaceActions.LinkCreated : WorkspaceActions.LinkChanged, caller.User.Id)
            {
                Target = ActivityTarget.Of(document),
                From = kept?.Access.ToString(),
                To = link!.Access.ToString()
            }, cancellationToken);
        return await views.LinkViewAsync(link!, cancellationToken);
    }
}

/// <summary>
/// Turns the Signed link off (C16.3 <c>DELETE documents/{id}/link</c>): revokes it, removes every share it gave and
/// closes those people's connections (C16.7). Nothing to revoke is fine. Works in the trash too.
/// </summary>
public sealed record RevokeLinkCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class RevokeLinkCommandValidator : AbstractValidator<RevokeLinkCommand>
{
    public RevokeLinkCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class RevokeLinkCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    ShareRevocations revocations,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<RevokeLinkCommand>
{
    public async Task Handle(RevokeLinkCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);

        IReadOnlyList<Guid> lostAccess = [];
        DateTimeOffset changedAt = default;
        ShareAccess? revoked = null;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            changedAt = time.GetUtcNow();
            revoked = null;
            if (await sharing.GetLiveLinkAsync(caller.Document.Id, LinkKind.Signed, ct) is { } link)
            {
                lostAccess = await LinkRevocation.RevokeAsync(sharing, link, changedAt.UtcDateTime, ct);
                await sharing.SaveChangesAsync(ct);
                revoked = link.Access;
            }
        }, cancellationToken);

        await revocations.DisconnectUsersAsync(caller.Document.Id, lostAccess, changedAt);
        if (revoked is { } level)
            await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.LinkRevoked, caller.User.Id)
            {
                Target = ActivityTarget.Of(caller.Document),
                From = level.ToString()
            }, cancellationToken);
    }
}

public static class LinkRevocation
{
    /// <summary>
    /// Revokes the link and removes the shares it gave; returns the people who held them, whose connections the caller
    /// closes once this is saved.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> RevokeAsync(
        IDocumentSharingRepository sharing, DocumentLink link, DateTime now, CancellationToken cancellationToken)
    {
        var holders = await sharing.ListUserIdsByLinkAsync(link.Id, cancellationToken);
        link.Revoke(now);
        await sharing.RemoveSharesByLinkAsync(link.Id, cancellationToken);
        return holders;
    }
}

/// <summary>
/// Redeems a Signed link (C16.3 <c>POST /api/links/{token}/redeem</c>) for any signed-in person, members of other
/// workspaces and people with no workspace at all included. It writes a Link share at the link's level, unless the
/// person's role already gives that much, and answers where to open the document. An unknown, revoked or expired token,
/// or a document in the trash or a workspace that can't be opened, is one answer: 404 <c>link-not-found</c>. A new
/// guest past the workspace's <c>guests</c> limit is 402.
/// </summary>
public sealed record RedeemLinkCommand(string Sub, string Token) : IRequest<LinkRedemptionView>;

public sealed class RedeemLinkCommandValidator : AbstractValidator<RedeemLinkCommand>
{
    public RedeemLinkCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
    }
}

public sealed class RedeemLinkCommandHandler(
    SharedDocumentOpener opener,
    IDocumentSharingRepository sharing,
    Domain.Users.IUserRepository users,
    IWorkspaceRepository workspaces,
    SharingGuests guests,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<RedeemLinkCommand, LinkRedemptionView>
{
    public async Task<LinkRedemptionView> Handle(RedeemLinkCommand request, CancellationToken cancellationToken)
    {
        if (!SecretTokens.IsWellFormed(request.Token, string.Empty))
            throw new LinkNotFoundException();
        var user = await users.RequireAsync(request.Sub, cancellationToken);

        var now = time.GetUtcNow().UtcDateTime;
        var link = await sharing.GetLinkByTokenAsync(request.Token, cancellationToken);
        if (link is null || link.Kind != LinkKind.Signed || !link.IsActiveAt(now))
            throw new LinkNotFoundException();
        var (document, workspace) = await opener.FindAsync(link.DocumentId, cancellationToken);

        var role = (await workspaces.GetMemberAsync(workspace.Id, user.Id, cancellationToken))?.Role;
        if (!DocumentAccess.RoleGives(role, document, link.Access))
        {
            ShareAccess? gained = null;
            await sharing.ExecuteLockedAsync(workspace.Id, async ct =>
            {
                var at = time.GetUtcNow().UtcDateTime;
                gained = null;
                // The link may have been revoked or changed while this waited for the lock.
                var current = await sharing.GetLiveLinkAsync(document.Id, LinkKind.Signed, ct);
                if (current is null || current.Id != link.Id || !current.IsActiveAt(at))
                    throw new LinkNotFoundException();

                var share = await sharing.GetShareAsync(document.Id, user.Id, ShareSource.Link, ct);
                if (share is null)
                {
                    await guests.RequireRoomForAsync(workspace, user.Id, role is not null, at, ct);
                    await sharing.AddShareAsync(DocumentShare.FromLink(current, user.Id, at), ct);
                    gained = current.Access;
                }
                else if (share.LinkId != current.Id || share.Access != current.Access)
                {
                    share.Redeemed(current, at);
                    gained = current.Access;
                }
                await sharing.SaveChangesAsync(ct);
            }, cancellationToken);

            // Opening the link again changes nothing and isn't logged; opening a new or changed one is.
            if (gained is { } level)
                await activity.RecordAsync(new ActivityEntry(workspace.Id, WorkspaceActions.LinkRedeemed, user.Id)
                {
                    PersonUserId = user.Id,
                    Target = ActivityTarget.Of(document),
                    To = level.ToString()
                }, cancellationToken);
        }

        return await opener.OpenAsync(request.Sub, document.Id, workspace, cancellationToken);
    }
}

/// <summary>
/// Opens a document for someone who came by its link or an invitation. What they may not know is one answer: 404
/// <c>link-not-found</c>.
/// </summary>
public sealed class SharedDocumentOpener(
    IDocumentRepository documents, IWorkspaceRepository workspaces, IDocumentAccessResolver documentAccess, TimeProvider time)
{
    /// <summary>The document and its workspace; not one in the trash, or in a workspace that can't be opened.</summary>
    public async Task<(Document Document, Workspace Workspace)> FindAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await documents.GetByIdAsync(documentId, cancellationToken);
        var workspace = document is null ? null : await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken);
        return document is null || document.IsTrashed || workspace is null || workspace.IsDeleted || !workspace.PlanAt(time).Included
            ? throw new LinkNotFoundException()
            : (document, workspace);
    }

    /// <summary>Where the document opens for them, at the level they have now.</summary>
    public async Task<LinkRedemptionView> OpenAsync(string sub, Guid documentId, Workspace workspace, CancellationToken cancellationToken)
    {
        var caller = await documentAccess.ResolveAsync(sub, documentId, cancellationToken) ?? throw new LinkNotFoundException();
        return caller.IsGuest
            ? new LinkRedemptionView(documentId, caller.Level, SharingUrls.SharedDocument(documentId), null)
            : new LinkRedemptionView(documentId, caller.Level, SharingUrls.MemberDocument(workspace.Slug, documentId), workspace.Slug);
    }
}
