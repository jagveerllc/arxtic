using System.Security.Cryptography;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Sharing.Groups;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Who has access to a document, for any member (CONTRACTS C16.3 <c>GET documents/{id}/sharing</c>). Link URLs are
/// only shown to members who can manage sharing; Viewers see who has access, read-only.
/// </summary>
public sealed record GetSharingQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<SharingView>;

public sealed class GetSharingQueryValidator : AbstractValidator<GetSharingQuery>
{
    public GetSharingQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class GetSharingQueryHandler(IDocumentAccessResolver documentAccess, SharingViewBuilder views)
    : IRequestHandler<GetSharingQuery, SharingView>
{
    public async Task<SharingView> Handle(GetSharingQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        return await views.ViewAsync(caller, cancellationToken);
    }
}

/// <summary>Builds the share dialog's views (C16.4).</summary>
public sealed class SharingViewBuilder(
    IDocumentSharingRepository sharing,
    IShareGroupRepository groups,
    GroupSharing groupViews,
    IUserRepository users,
    IWorkspaceRepository workspaces,
    SharingGuests guests,
    IOptions<AppOptions> app,
    IOptions<SharingOptions> settings,
    AppSecret secret,
    TimeProvider time,
    ILogger<SharingViewBuilder> logger)
{
    /// <summary>Members who may change shares and the link: Members and above, while the document isn't in the trash.</summary>
    public static bool CanManage(DocumentCaller caller) => caller.Role is not null && caller.CanEdit;

    /// <summary>Members who may publish a public page: Owners and Admins, while the document isn't in the trash.</summary>
    public static bool CanPublish(DocumentCaller caller) =>
        CanManage(caller) && caller.Role!.Value.Allows(WorkspacePermission.ManageSettings);

    public async Task<SharingView> ViewAsync(DocumentCaller caller, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var document = caller.Document;
        var canManage = CanManage(caller);

        var shares = await sharing.ListSharesAsync(document.Id, cancellationToken);
        var link = await sharing.GetLiveLinkAsync(document.Id, LinkKind.Signed, cancellationToken);
        var page = await sharing.GetLiveLinkAsync(document.Id, LinkKind.Public, cancellationToken);
        var links = link is null ? (IReadOnlyCollection<DocumentLink>)[] : [link];
        // Only shares that grant something now: a Link share of an expired or older link shows nothing. Group shares
        // show as their group (C16.8).
        var granting = shares
            .Where(s => s.Source != ShareSource.Group)
            .Where(s => s.Grants(s.LinkId is null ? null : links.FirstOrDefault(l => l.Id == s.LinkId), now) is not null)
            .ToList();

        var members = (await workspaces.ListMembersAsync(caller.Workspace.Id, cancellationToken)).Select(m => m.UserId).ToHashSet();
        var people = await PeopleAsync(
            granting.SelectMany(s => new[] { s.UserId, s.CreatedByUserId })
                .Concat(new[] { link?.CreatedByUserId, page?.CreatedByUserId }.OfType<Guid>()),
            cancellationToken);

        var guestCount = (await guests.ListAsync(caller.Workspace.Id, now, cancellationToken)).Count;
        return new SharingView(
            document.Restricted,
            caller.Level,
            canManage,
            CanPublish(caller) && (settings.Value.PublicPages || page is not null),
            link is null ? null : LinkView(link, canManage, granting.Count(s => s.LinkId == link.Id), people),
            // An existing publication may still be revoked. Never return the disabled link.
            page is null || !settings.Value.PublicPages && !CanPublish(caller)
                ? null : PageView(page, canManage && settings.Value.PublicPages, people),
            granting.Select(s => ShareView(s, members.Contains(s.UserId), people)).ToList(),
            new GuestCountView(guestCount, caller.Workspace.PlanAt(time).Limit(EntitlementKeys.Limits.Guests)))
        {
            PageHidden = document.PageHiddenAt is not null || caller.Workspace.HiddenAtUtc is not null,
            Groups = await groupViews.ShareViewsAsync(
                caller.Workspace.Id, await groups.ListSharesForDocumentAsync(document.Id, cancellationToken), cancellationToken),
            Invitations = !canManage ? [] : (await sharing.ListInvitationsAsync(document.Id, now, cancellationToken))
                .Select(i => new InvitationView(i.Id, i.Address, i.Access, i.ExpiresAt)).ToList()
        };
    }

    public async Task<DocumentShareView> ShareViewAsync(DocumentShare share, bool isMember, CancellationToken cancellationToken) =>
        ShareView(share, isMember, await PeopleAsync([share.UserId, share.CreatedByUserId], cancellationToken));

    public async Task<ShareLinkView> LinkViewAsync(DocumentLink link, CancellationToken cancellationToken)
    {
        var redemptions = (await sharing.ListUserIdsByLinkAsync(link.Id, cancellationToken)).Count;
        return LinkView(link, true, redemptions, await PeopleAsync([link.CreatedByUserId], cancellationToken));
    }

    public async Task<PublicPageLinkView> PageViewAsync(DocumentLink page, CancellationToken cancellationToken) =>
        PageView(page, true, await PeopleAsync([page.CreatedByUserId], cancellationToken));

    private ShareLinkView LinkView(DocumentLink link, bool canManage, int redemptions, IReadOnlyDictionary<Guid, User> people) =>
        new(canManage && Token(link) is { } token ? app.Value.BuildUrl(SharingUrls.Link(token)) : null, link.Access, link.ExpiresAt,
            link.CreatedAt, Ref(link.CreatedByUserId, people), redemptions);

    private PublicPageLinkView PageView(DocumentLink page, bool canManage, IReadOnlyDictionary<Guid, User> people) =>
        new(canManage && Token(page) is { } token ? app.Value.BuildUrl(SharingUrls.PublicPage(token)) : null, page.ShowCitations,
            page.ShowWaiting, page.ExpiresAt, page.CreatedAt, Ref(page.CreatedByUserId, people), Indexable: false);

    /// <summary>
    /// The link's token, for those who manage sharing. Null when no configured key reads it (<c>App:SigningSecret</c> changed without the old one in <c>App:PreviousSigningSecrets</c>):
    /// the link still works for those who have it, and turning it off and on again makes one the dialog can show.
    /// </summary>
    private string? Token(DocumentLink link)
    {
        var token = secret.Open(StoredSecrets.DocumentLink, link.Id, link.StoredToken);
        if (token is null)
            logger.LogWarning("The token of link {LinkId} can't be decrypted with the configured keys; its URL isn't shown", link.Id);
        return token;
    }

    private static DocumentShareView ShareView(DocumentShare share, bool isMember, IReadOnlyDictionary<Guid, User> people) =>
        new(share.Id,
            people.TryGetValue(share.UserId, out var user) ? UserRef.From(user) : UserRef.Unknown(share.UserId),
            share.Access, share.Source, isMember, share.CreatedAt, Ref(share.CreatedByUserId, people));

    private static UserRef Ref(Guid id, IReadOnlyDictionary<Guid, User> people) =>
        people.TryGetValue(id, out var user) ? UserRef.From(user) : UserRef.Unknown(id);

    private async Task<IReadOnlyDictionary<Guid, User>> PeopleAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return wanted.Count == 0
            ? new Dictionary<Guid, User>()
            : (await users.GetByIdsAsync(wanted, cancellationToken)).ToDictionary(u => u.Id);
    }
}
