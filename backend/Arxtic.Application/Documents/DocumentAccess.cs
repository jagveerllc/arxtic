using Arxtic.Application.Authorization;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents;

/// <summary>
/// What someone may do with a document (CONTRACTS C6, C12, C16.1). View and Comment are read-only; Suggest changes it only
/// through suggestions that someone at Edit accepts.
/// </summary>
public enum DocumentAccessLevel
{
    View,
    Comment,
    Suggest,
    Edit
}

/// <summary>
/// Who is asking about a document, and what they may do with it (CONTRACTS C16.3): the person, the document, its
/// workspace, their role there (null for a guest, someone who isn't a member and reaches it through a share) and
/// their effective <see cref="Level"/>, which <see cref="RestoredLevel"/> replaces once a document in the trash is
/// restored (the same level for one that isn't there).
/// </summary>
public sealed record DocumentCaller(
    User User,
    Document Document,
    Workspace Workspace,
    WorkspaceRole? Role,
    DocumentAccessLevel Level,
    DocumentAccessLevel RestoredLevel)
{
    public bool IsGuest => Role is null;

    public bool CanComment => Level >= DocumentAccessLevel.Comment;

    public bool CanEdit => Level == DocumentAccessLevel.Edit;

    /// <summary>The caller and the document, as handlers mostly need them: <c>var (caller, document) = …</c>.</summary>
    public void Deconstruct(out DocumentCaller caller, out Document document)
    {
        caller = this;
        document = Document;
    }
}

/// <summary>
/// The one place that decides a person's access to a document, from any route (CONTRACTS C16.1, C16.3): their
/// workspace role (which gives Members and Viewers nothing on a restricted document), raised by their shares, capped for
/// guests and Viewers and while the document is in the trash.
/// </summary>
public interface IDocumentAccessResolver
{
    /// <summary>The caller's access to a document from any route; null when they have none (callers answer 404).</summary>
    Task<DocumentCaller?> ResolveAsync(string? requesterSub, Guid documentId, CancellationToken cancellationToken);
}

/// <summary>
/// Shared document authorization over <see cref="IDocumentAccessResolver"/>. A document the caller can't see, or
/// one in another workspace than the route's, is not found, so callers can't tell the cases apart; a caller whose
/// role or level is too low for an action gets 403.
/// </summary>
public static class DocumentAccess
{
    /// <summary>
    /// For the workspace routes (<c>/api/workspaces/{slug}/…</c>): the caller is a member of the route's workspace,
    /// the document is in it, and their role allows <paramref name="permission"/>; for
    /// <see cref="WorkspacePermission.EditContent"/> their level on the document decides, as it is outside the trash. The
    /// level comes from the resolver, so a share can raise a Viewer to Suggest, and a restricted document can keep a Member
    /// at View.
    /// </summary>
    /// <param name="what">What the caller asked for, when it is a part of the document: what isn't found.</param>
    public static async Task<DocumentCaller> RequireAsync(
        IDocumentAccessResolver resolver,
        string? requesterSub,
        string slug,
        Guid documentId,
        WorkspacePermission permission,
        CancellationToken cancellationToken,
        string what = "Document")
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            throw new RuleException(403, "Authentication is required.");

        var caller = await resolver.ResolveAsync(requesterSub, documentId, cancellationToken);
        if (caller is null || caller.Role is not { } role || !string.Equals(caller.Workspace.Slug, slug, StringComparison.OrdinalIgnoreCase))
            throw new RuleException(404, $"{what} not found.");

        if (!role.Allows(permission))
            throw new RuleException(403, permission == WorkspacePermission.EditContent
                ? "Viewers can't change content in this workspace."
                : "Your role in this workspace doesn't allow this.");
        if (permission == WorkspacePermission.EditContent && caller.RestoredLevel < DocumentAccessLevel.Edit)
            throw new RuleException(403, "You can't change this document. Ask someone who can edit it for access.");

        return caller;
    }

    /// <summary>
    /// For routes outside a workspace (<c>/api/shared/documents/{id}/…</c>), members and guests alike: not found
    /// without access, 403 below <paramref name="level"/>.
    /// </summary>
    public static async Task<DocumentCaller> RequireAsync(
        IDocumentAccessResolver resolver,
        string? requesterSub,
        Guid documentId,
        DocumentAccessLevel level,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            throw new RuleException(403, "Authentication is required.");

        var caller = await resolver.ResolveAsync(requesterSub, documentId, cancellationToken)
                     ?? throw new RuleException(404, "Document not found.");
        if (caller.Level < level)
            throw new RuleException(403, level == DocumentAccessLevel.Comment
                ? "You can only view this document."
                : "You can't change this document.");
        return caller;
    }

    /// <summary>
    /// The level of someone who may edit the document outside the trash (they just made, copied or restored it): View while
    /// it is there, else Edit.
    /// </summary>
    public static DocumentAccessLevel EditorLevel(Document document) =>
        document.IsTrashed ? DocumentAccessLevel.View : DocumentAccessLevel.Edit;

    /// <summary>
    /// The level (CONTRACTS C16.1) outside the trash: the higher of the role's and the shares'. A restricted document gives
    /// Members and Viewers nothing for their role, and shares never raise a guest or a Viewer above Suggest. Null for none.
    /// </summary>
    public static DocumentAccessLevel? Effective(WorkspaceRole? role, bool restricted, ShareAccess? grant)
    {
        var editor = role?.Allows(WorkspacePermission.EditContent) == true;
        DocumentAccessLevel? own = role is not { } member || restricted && !member.Allows(WorkspacePermission.ManageSettings) ? null
            : editor ? DocumentAccessLevel.Edit
            : DocumentAccessLevel.View;
        if (grant is not { } granted)
            return own;
        var shared = Of(granted);
        if (!editor && shared > DocumentAccessLevel.Suggest)
            shared = DocumentAccessLevel.Suggest;
        return own > shared ? own : shared;
    }

    /// <summary>
    /// The level now: in the trash, a guest has none and nobody more than View, whatever <paramref name="level"/> they have
    /// outside it.
    /// </summary>
    public static DocumentAccessLevel? Now(WorkspaceRole? role, bool trashed, DocumentAccessLevel? level) =>
        !trashed || level is null ? level : role is null ? null : DocumentAccessLevel.View;

    /// <summary>Whether the role alone already gives a member as much as a share at <paramref name="access"/> would.</summary>
    public static bool RoleGives(WorkspaceRole? role, Document document, ShareAccess access) =>
        Effective(role, document.Restricted, null) >= Of(access);

    /// <summary>The highest of the shares' grants at <paramref name="now"/>, each Link share checked against its link.</summary>
    public static ShareAccess? Highest(IEnumerable<DocumentShare> shares, IReadOnlyCollection<DocumentLink> links, DateTime now)
    {
        ShareAccess? highest = null;
        foreach (var share in shares)
        {
            var link = share.LinkId is { } linkId ? links.FirstOrDefault(l => l.Id == linkId) : null;
            if (share.Grants(link, now) is { } granted && (highest is null || granted > highest))
                highest = granted;
        }
        return highest;
    }

    public static DocumentAccessLevel Of(ShareAccess access) => access switch
    {
        ShareAccess.Edit => DocumentAccessLevel.Edit,
        ShareAccess.Suggest => DocumentAccessLevel.Suggest,
        ShareAccess.Comment => DocumentAccessLevel.Comment,
        _ => DocumentAccessLevel.View
    };
}

/// <summary>
/// <see cref="IDocumentAccessResolver"/> over the repositories. A deleted workspace, or one whose
/// entitlements don't include this product, gives nobody access.
/// </summary>
public sealed class DocumentAccessResolver(
    IUserRepository users,
    IDocumentRepository documents,
    IWorkspaceRepository workspaces,
    DocumentShareGrants grants,
    TimeProvider clock) : IDocumentAccessResolver
{
    public async Task<DocumentCaller?> ResolveAsync(string? requesterSub, Guid documentId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requesterSub))
            return null;
        var user = await users.GetBySubAsync(requesterSub, cancellationToken);
        if (user is null)
            return null;
        var document = await documents.GetByIdAsync(documentId, cancellationToken);
        if (document is null)
            return null;
        var workspace = await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken);
        if (workspace is null || workspace.IsDeleted || !workspace.PlanAt(clock).Included)
            return null;

        var role = (await workspaces.GetMemberAsync(workspace.Id, user.Id, cancellationToken))?.Role;
        var grant = await grants.GrantAsync(document.Id, user.Id, cancellationToken);
        var restored = DocumentAccess.Effective(role, document.Restricted, grant);
        return DocumentAccess.Now(role, document.IsTrashed, restored) is { } level
            ? new DocumentCaller(user, document, workspace, role, level, restored!.Value)
            : null;
    }
}

/// <summary>What a person's shares on documents grant now (CONTRACTS C16.1), each Link share checked against its link.</summary>
public sealed class DocumentShareGrants(IDocumentSharingRepository sharing, TimeProvider time)
{
    /// <summary>
    /// The workspace's restricted documents that a member has no access to, or with <paramref name="toEdit"/> can't edit:
    /// every list of the workspace's documents leaves them out (C16.1). None for Owners and Admins.
    /// </summary>
    public async Task<IReadOnlyCollection<Guid>> HiddenFromAsync(
        Guid workspaceId, Guid userId, WorkspaceRole role, CancellationToken cancellationToken, bool toEdit = false) =>
        role.Allows(WorkspacePermission.ManageSettings)
            ? []
            : await sharing.ListRestrictedWithoutShareAsync(workspaceId, userId, toEdit, role.Allows(WorkspacePermission.EditContent),
                time.GetUtcNow().UtcDateTime, cancellationToken);

    /// <inheritdoc cref="HiddenFromAsync(Guid, Guid, WorkspaceRole, CancellationToken, bool)"/>
    public Task<IReadOnlyCollection<Guid>> HiddenFromAsync(WorkspaceCaller caller, CancellationToken cancellationToken, bool toEdit = false) =>
        HiddenFromAsync(caller.Workspace.Id, caller.User.Id, caller.Role, cancellationToken, toEdit);

    public async Task<ShareAccess?> GrantAsync(Guid documentId, Guid userId, CancellationToken cancellationToken) =>
        (await ByPersonAsync(await sharing.ListSharesAsync(documentId, userId, cancellationToken), cancellationToken)).GetValueOrDefault(userId);

    /// <summary>What everyone's shares on the document grant now.</summary>
    public async Task<IReadOnlyDictionary<Guid, ShareAccess?>> ByPersonAsync(Guid documentId, CancellationToken cancellationToken) =>
        await ByPersonAsync(await sharing.ListSharesAsync(documentId, cancellationToken), cancellationToken);

    private async Task<Dictionary<Guid, ShareAccess?>> ByPersonAsync(IReadOnlyList<DocumentShare> shares, CancellationToken cancellationToken)
    {
        var linkIds = shares.Where(s => s.LinkId is not null).Select(s => s.LinkId!.Value).Distinct().ToList();
        var links = linkIds.Count == 0 ? [] : await sharing.ListLinksAsync(linkIds, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        return shares.GroupBy(s => s.UserId).ToDictionary(own => own.Key, own => DocumentAccess.Highest(own, links, now));
    }
}
