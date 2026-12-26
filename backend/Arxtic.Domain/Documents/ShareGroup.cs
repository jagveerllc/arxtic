using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A named set of people a workspace shares documents with at once (CONTRACTS C16.8): a client's team, contractors,
/// the board. Its members may be members of the workspace (a share raises a Viewer to Comment) or guests. Sharing a
/// document with a group gives each of its members a <see cref="ShareSource.Group"/> share, kept in step as people
/// join and leave the group. Owners and Admins manage groups.
/// </summary>
public sealed class ShareGroup
{
    public const int MaxNameLength = 64;
    public const int MaxPerWorkspace = 100;
    public const int MaxMembers = 200;

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public string Name { get; private set; } = string.Empty;

    /// <summary>The name trimmed and lower-cased: unique per workspace.</summary>
    public string NameKey { get; private set; } = string.Empty;

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private ShareGroup() { } // For EF Core

    public ShareGroup(Guid workspaceId, string name, Guid createdByUserId, DateTime now)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));
        Id = Guid.NewGuid();
        WorkspaceId = workspaceId;
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        SetName(name, now);
    }

    public void Rename(string name, DateTime now) => SetName(name, now);

    /// <summary>The key a name is unique by: trimmed, inner whitespace collapsed, lower-cased.</summary>
    public static string KeyOf(string name) => Normalize(name).ToLowerInvariant();

    /// <summary>A name as stored: trimmed, on one line, inner whitespace collapsed.</summary>
    public static string Normalize(string name) =>
        string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private void SetName(string name, DateTime now)
    {
        var normalized = Normalize(name);
        if (normalized.Length == 0)
            throw new RuleException(400, "A group needs a name");
        if (normalized.Length > MaxNameLength)
            throw new RuleException(400, $"A group's name is at most {MaxNameLength} characters");
        Name = normalized;
        NameKey = normalized.ToLowerInvariant();
        UpdatedAt = now;
    }
}

/// <summary>One person in a <see cref="ShareGroup"/>. Not a foreign key to the user: users live in another context.</summary>
public sealed class ShareGroupMember
{
    public Guid GroupId { get; private set; }
    public Guid UserId { get; private set; }

    /// <summary>The group's workspace, copied so a person's groups are found per workspace.</summary>
    public Guid WorkspaceId { get; private set; }

    public DateTime AddedAt { get; private set; }

    private ShareGroupMember() { } // For EF Core

    public ShareGroupMember(ShareGroup group, Guid userId, DateTime now)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("User id is required", nameof(userId));
        GroupId = group.Id;
        WorkspaceId = group.WorkspaceId;
        UserId = userId;
        AddedAt = now;
    }
}

/// <summary>
/// A document shared with a <see cref="ShareGroup"/> at View or Comment (CONTRACTS C16.8). Each member of the group
/// holds a <see cref="ShareSource.Group"/> <see cref="DocumentShare"/> pointing here, at the same access.
/// </summary>
public sealed class DocumentGroupShare
{
    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public Guid GroupId { get; private set; }
    public ShareAccess Access { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private DocumentGroupShare() { } // For EF Core

    public DocumentGroupShare(Document document, ShareGroup group, ShareAccess access, Guid sharedByUserId, DateTime now)
    {
        if (document.WorkspaceId != group.WorkspaceId)
            throw new RuleException(400, "A group shares only its own workspace's documents");
        if (sharedByUserId == Guid.Empty)
            throw new ArgumentException("Sharer user id is required", nameof(sharedByUserId));
        Id = Guid.NewGuid();
        DocumentId = document.Id;
        WorkspaceId = document.WorkspaceId;
        GroupId = group.Id;
        Access = access;
        CreatedByUserId = sharedByUserId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public void ChangeAccess(ShareAccess access, DateTime now)
    {
        Access = access;
        UpdatedAt = now;
    }
}
