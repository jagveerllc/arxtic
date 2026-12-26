using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Workspaces;

/// <summary>
/// One entry in a workspace's activity log (CONTRACTS C50): who changed who has access to what. The actor and the
/// person the change was about are user IDs, named when the log is read, so a renamed person shows as they are now and
/// an erased one as a former member. <see cref="TargetLabel"/> keeps what the change was about as it was then (a
/// document's title, a project's or an agent token's name), for when it is gone.
/// </summary>
public sealed class WorkspaceActivity
{
    public const int MaxActionLength = 64;
    public const int MaxTargetKindLength = 32;
    public const int MaxTargetLabelLength = 300;
    public const int MaxSubjectLength = 64;
    public const int MaxValueLength = 200;

    /// <summary>How long entries are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(365);

    /// <summary>In the order entries were recorded; the log pages by it.</summary>
    public long Id { get; private set; }

    public Guid WorkspaceId { get; private set; }

    public DateTime OccurredAt { get; private set; }

    /// <summary>One of <see cref="WorkspaceActions"/>.</summary>
    public string Action { get; private set; } = string.Empty;

    /// <summary>Who made the change; null once they are erased.</summary>
    public Guid? ActorUserId { get; private set; }

    /// <summary>The person the change was about (who a document was shared with), if any.</summary>
    public Guid? PersonUserId { get; private set; }

    /// <summary>What the change was about when it isn't the workspace or a person: one of <see cref="ActivityTargetKinds"/>.</summary>
    public string? TargetKind { get; private set; }

    public Guid? TargetId { get; private set; }

    public string? TargetLabel { get; private set; }

    /// <summary>A connected account's provider (<c>github</c>), or a group's name as it was then.</summary>
    public string? Subject { get; private set; }

    /// <summary>The value before the change (a role, a level, a name), when it has one.</summary>
    public string? From { get; private set; }

    /// <summary>The value after the change.</summary>
    public string? To { get; private set; }

    private WorkspaceActivity() { } // For EF Core

    public static WorkspaceActivity Create(
        Guid workspaceId, string action, DateTime occurredAt, Guid? actorUserId, Guid? personUserId = null,
        string? targetKind = null, Guid? targetId = null, string? targetLabel = null, string? subject = null,
        string? from = null, string? to = null)
    {
        if (!WorkspaceActions.IsKnown(action))
            throw new RuleException(400, $"Unknown activity action '{action}'.");
        if (targetKind is not null && !ActivityTargetKinds.IsKnown(targetKind))
            throw new RuleException(400, $"Unknown activity target '{targetKind}'.");
        return new WorkspaceActivity
        {
            WorkspaceId = workspaceId,
            Action = action,
            OccurredAt = DateTime.SpecifyKind(occurredAt, DateTimeKind.Utc),
            ActorUserId = actorUserId,
            PersonUserId = personUserId,
            TargetKind = targetKind,
            TargetId = targetKind is null ? null : targetId,
            TargetLabel = targetKind is null ? null : Clip(OneLine(targetLabel), MaxTargetLabelLength),
            Subject = Clip(subject, MaxSubjectLength),
            From = Clip(OneLine(from), MaxValueLength),
            To = Clip(OneLine(to), MaxValueLength)
        };
    }

    private static string? OneLine(string? value) =>
        value is null ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? Clip(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}

/// <summary>The kinds of thing an activity entry can be about.</summary>
public static class ActivityTargetKinds
{
    public const string Document = "document";
    public const string Project = "project";
    public const string AgentToken = "agent_token";

    public static bool IsKnown(string kind) => kind is Document or Project or AgentToken;
}

/// <summary>
/// The actions the activity log records (CONTRACTS C50.2), grouped in the categories the log filters by. Accounts
/// manages members and the team itself, and keeps their log.
/// </summary>
public static class WorkspaceActions
{
    public const string ShareAdded = "share.added";
    public const string ShareChanged = "share.changed";
    public const string ShareRemoved = "share.removed";
    public const string InvitationSent = "invitation.sent";
    public const string InvitationWithdrawn = "invitation.withdrawn";
    public const string InvitationAccepted = "invitation.accepted";
    public const string LinkCreated = "link.created";
    public const string LinkChanged = "link.changed";
    public const string LinkRevoked = "link.revoked";
    public const string LinkRedeemed = "link.redeemed";
    public const string GroupCreated = "group.created";
    public const string GroupRenamed = "group.renamed";
    public const string GroupDeleted = "group.deleted";
    public const string GroupMemberAdded = "group.member_added";
    public const string GroupMemberRemoved = "group.member_removed";
    public const string GroupShareAdded = "group_share.added";
    public const string GroupShareChanged = "group_share.changed";
    public const string GroupShareRemoved = "group_share.removed";
    public const string DocumentRestricted = "document.restricted";
    public const string DocumentOpened = "document.opened";

    public const string PagePublished = "page.published";
    public const string PageChanged = "page.changed";
    public const string PageUnpublished = "page.unpublished";

    public const string AccountConnected = "account.connected";
    public const string AccountDisconnected = "account.disconnected";

    public const string AgentTokenCreated = "agent_token.created";
    public const string AgentTokenRevoked = "agent_token.revoked";

    public const string ExportRequested = "export.requested";

    public const string Sharing = "sharing";
    public const string PublicPages = "public_pages";
    public const string Accounts = "accounts";
    public const string Agents = "agents";
    public const string Exports = "exports";

    /// <summary>Every category and its actions, in the order the log's filter lists them.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Categories { get; } =
        new Dictionary<string, IReadOnlyList<string>>
        {
            [Sharing] =
            [
                ShareAdded, ShareChanged, ShareRemoved, InvitationSent, InvitationWithdrawn, InvitationAccepted, LinkCreated,
                LinkChanged, LinkRevoked, LinkRedeemed, GroupCreated, GroupRenamed, GroupDeleted, GroupMemberAdded,
                GroupMemberRemoved, GroupShareAdded, GroupShareChanged, GroupShareRemoved, DocumentRestricted, DocumentOpened
            ],
            [PublicPages] = [PagePublished, PageChanged, PageUnpublished],
            [Accounts] = [AccountConnected, AccountDisconnected],
            [Agents] = [AgentTokenCreated, AgentTokenRevoked],
            [Exports] = [ExportRequested]
        };

    private static readonly Dictionary<string, string> CategoryByAction =
        Categories.SelectMany(c => c.Value.Select(action => (action, c.Key))).ToDictionary(x => x.action, x => x.Key);

    public static bool IsKnown(string action) => CategoryByAction.ContainsKey(action);

    /// <summary>The action's category, or null for an action this version doesn't know.</summary>
    public static string? CategoryOf(string action) => CategoryByAction.GetValueOrDefault(action);
}
