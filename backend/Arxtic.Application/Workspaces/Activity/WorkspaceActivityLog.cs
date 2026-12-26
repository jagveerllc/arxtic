using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Runtime.Keys;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Workspaces.Activity;

/// <summary>What an entry in the activity log is about, as it was when it was recorded (CONTRACTS C50.1).</summary>
public sealed record ActivityTarget(string Kind, Guid Id, string Label)
{
    public static ActivityTarget Of(Document document) => new(ActivityTargetKinds.Document, document.Id, document.Title);

    public static ActivityTarget Of(Project project) => new(ActivityTargetKinds.Project, project.Id, project.Name);

    public static ActivityTarget Of(ApiKey key) => new(ActivityTargetKinds.AgentToken, key.Id, key.Name);
}

/// <summary>One change to record: <see cref="Action"/> is one of <see cref="WorkspaceActions"/>.</summary>
public sealed record ActivityEntry(Guid WorkspaceId, string Action, Guid? ActorUserId)
{
    /// <summary>The person the change was about: who a document was shared with.</summary>
    public Guid? PersonUserId { get; init; }

    public ActivityTarget? Target { get; init; }

    /// <summary>A connected account's provider, or a group's name.</summary>
    public string? Subject { get; init; }

    public string? From { get; init; }

    public string? To { get; init; }
}

/// <summary>
/// Records who changed who has access to what in a workspace (CONTRACTS C50): sharing, public pages,
/// connected accounts, API keys and exports.
/// </summary>
public interface IWorkspaceActivityLog
{
    /// <summary>
    /// Records <paramref name="entry"/>, after the change it describes was saved. Never throws: a change that was made
    /// stands even when its entry can't be written, which is logged as a warning instead. So the log may miss an
    /// entry, but never shows a change that didn't happen.
    /// </summary>
    Task RecordAsync(ActivityEntry entry, CancellationToken cancellationToken = default);
}

public sealed class WorkspaceActivityLog(
    IWorkspaceActivityRepository repository,
    TimeProvider time,
    ILogger<WorkspaceActivityLog> logger) : IWorkspaceActivityLog
{
    public async Task RecordAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        try
        {
            var target = entry.Target;
            var row = WorkspaceActivity.Create(
                entry.WorkspaceId, entry.Action, time.GetUtcNow().UtcDateTime, entry.ActorUserId, entry.PersonUserId,
                target?.Kind, target?.Id, target?.Label, entry.Subject, entry.From, entry.To);
            // Not the request's token: the change is already made, so its entry is written even if the caller has gone.
            await repository.AddAsync(row, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't record {Action} in workspace {WorkspaceId}'s activity log", entry.Action, entry.WorkspaceId);
        }
    }
}
