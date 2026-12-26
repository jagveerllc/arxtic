using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.Documents.Sharing.Groups;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Who has access to a document (CONTRACTS C16.4 <c>Sharing</c>): whether it is <see cref="Restricted"/> to the people it is
/// shared with and the workspace's Owners and Admins (C16.9), the caller's own level, whether they may change
/// shares and the link (<see cref="CanManage"/>) and publish (<see cref="CanPublish"/>), the Signed link, the public
/// page, the shares with people (not those a group gave), and the workspace's guests against its limit.
/// </summary>
public sealed record SharingView(
    bool Restricted,
    DocumentAccessLevel Access,
    bool CanManage,
    bool CanPublish,
    ShareLinkView? Link,
    PublicPageLinkView? PublicPage,
    IReadOnlyList<DocumentShareView> Shares,
    GuestCountView Guests)
{
    /// <summary>The groups the document is shared with (C16.8), oldest first.</summary>
    public IReadOnlyList<DocumentGroupShareView> Groups { get; init; } = [];

    /// <summary>A moderator hid the public page, or everything public of this person or Team: nobody can open one.</summary>
    public bool PageHidden { get; init; }

    /// <summary>The open invitations by email (C16.10), oldest first. Empty for those who can't manage sharing.</summary>
    public IReadOnlyList<InvitationView> Invitations { get; init; } = [];
}

/// <summary>An open invitation (C16.10). The one place that shows an email address.</summary>
public sealed record InvitationView(Guid Id, string Address, ShareAccess Access, DateTime ExpiresAt);

/// <summary>What inviting an address did: whether Accounts sends the email, and the link to pass on if it doesn't.</summary>
public sealed record SentInvitationView(Guid Id, string Address, ShareAccess Access, DateTime ExpiresAt, string Url, bool Sent);

/// <summary>The workspace's guests, and its <c>guests</c> limit (null for unlimited).</summary>
public sealed record GuestCountView(int Count, int? Limit);

/// <summary>A share (C16.4 <c>DocumentShare</c>). <see cref="IsMember"/>: the person is also a member of the workspace.</summary>
public sealed record DocumentShareView(
    Guid Id, UserRef User, ShareAccess Access, ShareSource Source, bool IsMember, DateTime CreatedAt, UserRef CreatedBy);

/// <summary>
/// The Signed link (C16.4 <c>ShareLink</c>). <see cref="Url"/> (<c>{App:PublicUrl}/l/{token}</c>) only for callers
/// who can manage sharing. <see cref="Redemptions"/>: the people holding a share from it.
/// </summary>
public sealed record ShareLinkView(string? Url, ShareAccess Access, DateTime? ExpiresAt, DateTime CreatedAt, UserRef CreatedBy, int Redemptions);

/// <summary>The public page's settings (C16.4 <c>PublicPage</c>); <see cref="Url"/> is <c>{App:PublicUrl}/p/{token}</c>.</summary>
public sealed record PublicPageLinkView(
    string? Url, bool ShowCitations, bool ShowWaiting, DateTime? ExpiresAt, DateTime CreatedAt, UserRef CreatedBy, bool Indexable);

/// <summary>Someone the document could be shared with (C16.4 <c>ShareCandidate</c>). No email.</summary>
public sealed record ShareCandidateView(
    Guid UserId, string Name, bool IsMember, WorkspaceRole? Role, DocumentAccessLevel? CurrentAccess);

/// <summary>
/// What redeeming a link gave (C16.4 <c>LinkRedemption</c>): the caller's level now, where the SPA goes next, and the
/// workspace's slug for members only.
/// </summary>
public sealed record LinkRedemptionView(Guid DocumentId, DocumentAccessLevel Access, string Url, string? WorkspaceSlug);

/// <summary>A document shared with the caller, who isn't a member of its workspace (C16.4 <c>SharedDocument</c>).</summary>
public sealed record SharedDocumentView(
    Guid Id, string Title, string WorkspaceName, DocumentAccessLevel Access, UserRef SharedBy, DateTime SharedAt, DateTime? LastEditedAt);

/// <summary>One document through the shared routes (C16.4 <c>SharedDocumentDetail</c>).</summary>
public sealed record SharedDocumentDetailView(
    Guid Id,
    string Title,
    string? Brief,
    string WorkspaceName,
    DocumentAccessLevel Access,
    UserRef CreatedBy,
    DateTime? LastEditedAt,
    int LiveSectionCount,
    bool IsGuest)
{
    /// <summary>Where the document's review stands (C12.2), for the header's badge; null when it isn't reviewed.</summary>
    public DocumentReviewView? Review { get; init; }
}

/// <summary>
/// A live section as readers see it (C16.4 <c>LiveSectionBadge</c>): no instruction or settings, and of its sources only
/// how many there are and when they were last read.
/// </summary>
public sealed record LiveSectionBadgeView(
    Guid Id, string Title, LiveSectionMode Mode, LiveSectionState State, DateTime? LastChangedAt, int Sources, DateTime? CheckedAt);

/// <summary>Where the SPA opens documents and links (C16.4, C21).</summary>
public static class SharingUrls
{
    public static string Link(string token) => $"/l/{token}";

    public static string Invitation(Guid documentId) => $"/invited/{documentId}";

    public static string PublicPage(string token) => $"/p/{token}";

    public static string MemberDocument(string workspaceSlug, Guid documentId) => $"/w/{workspaceSlug}/d/{documentId}";

    public static string SharedDocument(Guid documentId) => $"/shared/d/{documentId}";
}
