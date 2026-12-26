using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Entitlements;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// What sharing this server offers (CONTRACTS C16.3).
/// </summary>
public sealed class SharingOptions
{
    /// <summary>Controls publishing and anonymous page and file reads. Owners can always revoke a page.</summary>
    public bool PublicPages { get; set; } = true;
}

/// <summary>
/// The workspace's guests (CONTRACTS C16.2, C16.6): people with an active share on one of its documents who aren't
/// members. They never take seats; the <c>guests</c> limit caps how many there may be.
/// </summary>
public sealed class SharingGuests(IDocumentSharingRepository sharing, IWorkspaceRepository workspaces, TimeProvider clock)
{
    public async Task<IReadOnlyCollection<Guid>> ListAsync(Guid workspaceId, DateTime now, CancellationToken cancellationToken)
    {
        var withShares = await sharing.ListActiveShareUserIdsAsync(workspaceId, now, cancellationToken);
        if (withShares.Count == 0)
            return [];
        var members = (await workspaces.ListMembersAsync(workspaceId, cancellationToken)).Select(m => m.UserId).ToHashSet();
        return withShares.Where(id => !members.Contains(id)).ToHashSet();
    }

    /// <summary>
    /// 402 <c>limit-reached</c> (<c>limit: guests</c>) when giving <paramref name="userId"/> a share would add a guest
    /// past the limit; null is someone who isn't known yet. Members and existing guests never count against it. Call it
    /// inside the workspace's sharing lock.
    /// </summary>
    public async Task RequireRoomForAsync(Workspace workspace, Guid? userId, bool isMember, DateTime now, CancellationToken cancellationToken)
    {
        if (isMember || workspace.PlanAt(clock).Limit(EntitlementKeys.Limits.Guests) is null)
            return;
        var guests = await ListAsync(workspace.Id, now, cancellationToken);
        if (userId is not { } id || !guests.Contains(id))
            workspace.PlanAt(clock).RequireRoom(EntitlementKeys.Limits.Guests, guests.Count);
    }
}

/// <summary>
/// Ends collab access that a sharing change took away (CONTRACTS C16.7): a share deleted or lowered, a guest leaving,
/// the link revoked, rotated, lowered or expired, the document restricted. Called once the change is saved, with the time of the change on this
/// server's clock in milliseconds, so the collab service refuses every token issued before it, on <c>doc:</c> and
/// <c>view:</c> alike. Never throws: each call gets <see cref="Timeout"/>, and one the collab service didn't answer is
/// retried in the background (<see cref="CollabRetries"/>). A raised level needs no call: it applies at the next
/// reconnect.
/// </summary>
public sealed class ShareRevocations(
    ICollabClient collab, CollabRetries retries, IOptions<CollabOptions> options, ILogger<ShareRevocations> logger)
{
    /// <summary>How long one call may take, on the request that made the change.</summary>
    public TimeSpan Timeout { get; init; } = CollabRevocations.DefaultTimeout;

    /// <summary>One person's connections to the document.</summary>
    public Task DisconnectUserAsync(Guid documentId, Guid userId, DateTimeOffset changedAt) =>
        RunAsync($"share:{documentId}:user:{userId}:{changedAt.ToUnixTimeMilliseconds()}",
            $"disconnecting user {userId} from document {documentId}",
            (client, ct) => client.DisconnectAsync(documentId, userId, changedAt, ct));

    /// <summary>Every connection to the document: whoever may still open it connects again.</summary>
    public Task DisconnectEveryoneAsync(Guid documentId, DateTimeOffset changedAt) =>
        RunAsync($"share:{documentId}:everyone:{changedAt.ToUnixTimeMilliseconds()}", $"disconnecting everyone from document {documentId}",
            (client, ct) => client.DisconnectAsync(documentId, null, changedAt, ct));

    /// <summary>
    /// These people's connections to the document: one <c>userIds</c> call, or a document-wide one past
    /// <see cref="ICollabClient.MaxDisconnectUsers"/>. Nothing for nobody.
    /// </summary>
    public Task DisconnectUsersAsync(Guid documentId, IReadOnlyCollection<Guid> userIds, DateTimeOffset changedAt)
    {
        var users = userIds.Distinct().ToList();
        if (users.Count == 0)
            return Task.CompletedTask;
        return users.Count > ICollabClient.MaxDisconnectUsers
            ? DisconnectEveryoneAsync(documentId, changedAt)
            : RunAsync($"share:{documentId}:users:{changedAt.ToUnixTimeMilliseconds()}:{users.Count}:{users.Min()}", $"disconnecting {users.Count} users from document {documentId}",
                (client, ct) => client.DisconnectUsersAsync(documentId, users, changedAt, ct));
    }

    private async Task RunAsync(string key, string what, Func<ICollabClient, CancellationToken, Task> call)
    {
        // Its own time limit, not the request's: the change is saved, so this should run even if the client went away.
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            await call(collab, timeout.Token).WaitAsync(Timeout);
        }
        catch (Exception ex)
        {
            var retry = CollabRetries.IsTransient(ex);
            logger.Log(options.Value.ServiceConfigured ? LogLevel.Warning : LogLevel.Debug,
                "Couldn't finish {What}{Retry}: {Reason}", what,
                retry ? "; retrying in the background" : "; their tokens expire within 15 minutes",
                ex is TimeoutException or OperationCanceledException ? "no answer" : ex.Message);
            if (retry)
                retries.Retry(key, what, call);
        }
        finally
        {
            await timeout.CancelAsync();
        }
    }
}
