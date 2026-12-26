using Arxtic.Application.Documents;

namespace Arxtic.Application.Documents.Collab;

/// <summary>
/// Who connects to which document, and how. <paramref name="IssuedAt"/> (now when null) is when the request began,
/// before its access was read: a token whose access predates a change is then always older than the change (C6).
/// <paramref name="Guest"/> marks someone who isn't a member of the document's workspace (the <c>gst</c> claim, C17).
/// </summary>
public sealed record CollabTokenSubject(
    Guid UserId, Guid DocumentId, Guid WorkspaceId, DocumentAccessLevel Access, string Name, DateTimeOffset? IssuedAt = null,
    bool Guest = false);

/// <summary>A signed collab token and when it expires.</summary>
public sealed record IssuedCollabToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Issues the short-lived JWTs (HS256 with <c>Collab:TokenSecret</c>) the collab service accepts on its WebSocket.
/// </summary>
public interface ICollabTokenIssuer
{
    /// <summary>The longest a token lives.</summary>
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <exception cref="CollabUnavailableException"><c>Collab:TokenSecret</c> isn't set.</exception>
    IssuedCollabToken Issue(CollabTokenSubject subject);
}
