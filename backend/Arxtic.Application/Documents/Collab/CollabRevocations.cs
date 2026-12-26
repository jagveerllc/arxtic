using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// Ends collab access that a membership change took away (CONTRACTS C7, Revocation): a member removed or leaving, a
/// role that loses edit rights, a deleted workspace. The collab service closes the user's connections in the
/// workspace and refuses their older tokens. The membership change has already been saved and never fails because
/// of collab: each call gets <see cref="Timeout"/> (3 s), and one the collab service didn't answer is retried in the
/// background for about two minutes (<see cref="CollabRetries"/>); a token it couldn't revoke expires within 15
/// minutes anyway.
/// </summary>
public sealed class CollabRevocations(
    ICollabClient collab, CollabRetries retries, IOptions<CollabOptions> options, ILogger<CollabRevocations> logger, TimeProvider time)
{
    /// <summary>Whether going from <paramref name="from"/> to <paramref name="to"/> loses access a collab token carries.</summary>
    public static bool LosesCollabAccess(WorkspaceRole from, WorkspaceRole? to) =>
        to is not { } next
        || (from.Allows(WorkspacePermission.EditContent) && !next.Allows(WorkspacePermission.EditContent))
        // Owners and Admins open every restricted document (CONTRACTS C16.9), others only what is shared with them.
        || (from.Allows(WorkspacePermission.ManageSettings) && !next.Allows(WorkspacePermission.ManageSettings));

    /// <summary>
    /// How long one revocation may take. It runs on the request that changed the membership (and on the affected
    /// user's own request in the sign-in that stores their workspaces), so a collab service that hangs must not hold it for the HTTP
    /// client's 30 seconds.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The time limit of each call; <see cref="DefaultTimeout"/> unless a test sets another.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Revokes each user's collab access in the workspace. Never throws.</summary>
    public Task RevokeAsync(Guid workspaceId, IEnumerable<Guid> userIds) =>
        RevokeAsync(userIds.Select(userId => (workspaceId, userId)));

    public Task RevokeAsync(Guid workspaceId, Guid userId) => RevokeAsync([(workspaceId, userId)]);

    /// <summary>
    /// Revokes each (workspace, user) pair, all at once, each within <see cref="Timeout"/>, so the whole batch takes
    /// about one timeout at most. Called once the change is saved: tokens issued before now, on this server's clock,
    /// are refused (and a retry sends the same time). Never throws.
    /// </summary>
    public async Task RevokeAsync(IEnumerable<(Guid WorkspaceId, Guid UserId)> revocations)
    {
        var changedAt = time.GetUtcNow();
        await Task.WhenAll(revocations.Distinct().Select(r => RevokeOneAsync(r.WorkspaceId, r.UserId, changedAt)));
    }

    private async Task RevokeOneAsync(Guid workspaceId, Guid userId, DateTimeOffset changedAt)
    {
        // Its own time limit, not the request's token: the change is saved, so the revocation should run even if the
        // client went away, but never for long.
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            // WaitAsync bounds the wait even for a client that ignores its token.
            await collab.DisconnectWorkspaceUserAsync(workspaceId, userId, changedAt, timeout.Token).WaitAsync(Timeout);
            logger.LogInformation("Revoked user {UserId}'s collab access in workspace {WorkspaceId}", userId, workspaceId);
        }
        catch (Exception ex)
        {
            var reason = ex is TimeoutException or OperationCanceledException
                ? $"no answer within {Timeout.TotalSeconds:0.#} s"
                : ex.Message;
            // Without a collab service there are no connections to close.
            var configured = options.Value.ServiceConfigured;
            var retry = CollabRetries.IsTransient(ex);
            logger.Log(configured ? LogLevel.Warning : LogLevel.Debug,
                "Couldn't revoke user {UserId}'s collab access in workspace {WorkspaceId}{Retry}: {Reason}",
                userId, workspaceId, retry ? "; retrying in the background" : "; their tokens expire within 15 minutes", reason);
            if (retry)
                retries.Retry(CollabRetries.WorkspaceUserKey(workspaceId, userId), $"revoking user {userId}'s collab access in workspace {workspaceId}",
                    (client, ct) => client.DisconnectWorkspaceUserAsync(workspaceId, userId, changedAt, ct));
        }
        finally
        {
            // Stops a call still running past the limit before the token source goes away.
            await timeout.CancelAsync();
        }
    }
}
