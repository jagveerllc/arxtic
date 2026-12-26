using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Documents.Sharing.Groups;

/// <summary>A group in the workspace's list (CONTRACTS C16.8 <c>ShareGroup</c>).</summary>
public sealed record ShareGroupView(Guid Id, string Name, int MemberCount, int DocumentCount, DateTime CreatedAt, UserRef CreatedBy);

/// <summary>
/// A person in a group (C16.8 <c>ShareGroupMember</c>). <see cref="IsMember"/> and <see cref="Role"/>: their place in
/// the workspace now; a group's guests have neither.
/// </summary>
public sealed record ShareGroupMemberView(UserRef User, bool IsMember, WorkspaceRole? Role, DateTime AddedAt);

/// <summary>A document the group is shared with (C16.8 <c>GroupDocument</c>).</summary>
public sealed record GroupDocumentView(Guid ShareId, Guid DocumentId, string Title, ShareAccess Access, bool IsTrashed, DateTime SharedAt);

/// <summary>
/// One group with its members and documents (C16.8 <c>ShareGroupDetail</c>). <see cref="CanManage"/>: the caller is
/// an Owner or Admin, who may rename it, delete it and change its members. <see cref="Documents"/> lists the newest
/// <see cref="GroupSharing.MaxListedDocuments"/>; <see cref="DocumentCount"/> counts them all.
/// </summary>
public sealed record ShareGroupDetailView(
    Guid Id,
    string Name,
    DateTime CreatedAt,
    UserRef CreatedBy,
    bool CanManage,
    IReadOnlyList<ShareGroupMemberView> Members,
    int DocumentCount,
    IReadOnlyList<GroupDocumentView> Documents);

/// <summary>A group as the share dialog names it (C16.8 <c>ShareGroupRef</c>).</summary>
public sealed record ShareGroupRef(Guid Id, string Name, int MemberCount);

/// <summary>A document's share with a group (C16.8 <c>DocumentGroupShare</c>).</summary>
public sealed record DocumentGroupShareView(Guid Id, ShareGroupRef Group, ShareAccess Access, DateTime CreatedAt, UserRef CreatedBy);

/// <summary>Someone who could join a group (C16.8 <c>GroupCandidate</c>). No email.</summary>
public sealed record GroupCandidateView(Guid UserId, string Name, bool IsMember, WorkspaceRole? Role);

/// <summary>409 <c>group-name-taken</c>: another group of the workspace has that name, ignoring case.</summary>
public sealed class GroupNameTakenException()
    : ProblemException("group-name-taken", 409, "Group name taken", "Another group in this workspace already has that name.");
