using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>What a share or a link grants. Edit is only for members, on a restricted document (CONTRACTS C16.1).</summary>
public enum ShareAccess
{
    View,
    Comment,
    Suggest,
    Edit
}

/// <summary>
/// How a share came about: given to the person, written when they redeemed the document's link, or held because the
/// document is shared with a group they're in (CONTRACTS C16.8).
/// </summary>
public enum ShareSource
{
    Direct,
    Link,
    Group
}

/// <summary>
/// One person's access to one document beyond their workspace role (CONTRACTS C16.2): a Direct share someone with
/// edit rights gave them, a Link share written when they redeemed the document's Signed link, or a Group share held
/// for each member of a group the document is shared with (C16.8). A Link share only counts while its link is the
/// document's current one, and never above the link's own access, so revoking or lowering the link takes effect at
/// once. A person has at most one Direct and one Link share on a document, and one Group share per group share.
/// </summary>
public class DocumentShare
{
    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }

    /// <summary>The document's workspace, copied so guests can be counted per workspace.</summary>
    public Guid WorkspaceId { get; private set; }

    /// <summary>The person the share is for. Not a foreign key: users live in another context.</summary>
    public Guid UserId { get; private set; }

    public ShareAccess Access { get; private set; }
    public ShareSource Source { get; private set; }

    /// <summary>The link a Link share came from; null otherwise.</summary>
    public Guid? LinkId { get; private set; }

    /// <summary>The group share a Group share is held for; null otherwise.</summary>
    public Guid? GroupShareId { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private DocumentShare() { } // For EF Core

    private DocumentShare(Guid documentId, Guid workspaceId, Guid userId, ShareAccess access, ShareSource source, Guid? linkId,
        Guid createdByUserId, DateTime now, Guid? groupShareId = null)
    {
        if (documentId == Guid.Empty)
            throw new ArgumentException("Document id is required", nameof(documentId));
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (userId == Guid.Empty)
            throw new ArgumentException("User id is required", nameof(userId));
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));

        Id = Guid.NewGuid();
        DocumentId = documentId;
        WorkspaceId = workspaceId;
        UserId = userId;
        Access = access;
        Source = source;
        LinkId = linkId;
        GroupShareId = groupShareId;
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    /// <summary>A share given to <paramref name="userId"/> by <paramref name="sharedByUserId"/>.</summary>
    public static DocumentShare Direct(Document document, Guid userId, ShareAccess access, Guid sharedByUserId, DateTime now) =>
        new(document.Id, document.WorkspaceId, userId, access, ShareSource.Direct, null, sharedByUserId, now);

    /// <summary>The share <paramref name="userId"/> gets by redeeming <paramref name="link"/>, at the link's access.</summary>
    public static DocumentShare FromLink(DocumentLink link, Guid userId, DateTime now)
    {
        if (link.Kind != LinkKind.Signed)
            throw new RuleException(400, "Only a Signed link grants a share");
        return new(link.DocumentId, link.WorkspaceId, userId, link.Access, ShareSource.Link, link.Id, userId, now);
    }

    /// <summary>
    /// The share <paramref name="userId"/> holds because <paramref name="groupShare"/> shares the document with a group
    /// they're in: its access, and its sharer as the share's.
    /// </summary>
    public static DocumentShare FromGroup(DocumentGroupShare groupShare, Guid userId, DateTime now) =>
        new(groupShare.DocumentId, groupShare.WorkspaceId, userId, groupShare.Access, ShareSource.Group, null,
            groupShare.CreatedByUserId, now, groupShare.Id);

    /// <summary>Changes a Direct or Group share's access.</summary>
    public void ChangeAccess(ShareAccess access, DateTime now)
    {
        Access = access;
        UpdatedAt = now;
    }

    /// <summary>
    /// Points a Link share at <paramref name="link"/> (the person redeemed the current link after an older one), at
    /// the link's access.
    /// </summary>
    public void Redeemed(DocumentLink link, DateTime now)
    {
        if (Source != ShareSource.Link || link.Kind != LinkKind.Signed)
            throw new InvalidOperationException("Only a Link share is redeemed");
        LinkId = link.Id;
        Access = link.Access;
        UpdatedAt = now;
    }

    /// <summary>
    /// What this share grants now: a Direct or Group share its access; a Link share the lower of its access and its link's,
    /// while <paramref name="link"/> is its link and is still current at <paramref name="now"/>; otherwise nothing.
    /// </summary>
    public ShareAccess? Grants(DocumentLink? link, DateTime now)
    {
        if (Source != ShareSource.Link)
            return Access;
        if (link is null || link.Id != LinkId || !link.IsActiveAt(now))
            return null;
        return Access < link.Access ? Access : link.Access;
    }
}
