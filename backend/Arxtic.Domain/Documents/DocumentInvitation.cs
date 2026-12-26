namespace Arxtic.Domain.Documents;

/// <summary>
/// A document shared with an email address instead of a person (CONTRACTS C16.10). Whoever signs in with that address,
/// verified, and opens the invitation gets a share in its place. The address is kept only here, until the invitation is
/// accepted, withdrawn or <see cref="Lifetime"/> old. An address has one per document.
/// </summary>
public class DocumentInvitation
{
    public const int AddressMaxLength = 254;

    /// <summary>The most open invitations a document has.</summary>
    public const int MaxPerDocument = 100;

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }

    /// <summary>In lower case.</summary>
    public string Address { get; private set; } = string.Empty;

    /// <summary>What accepting it gives: at most Suggest, as for any guest.</summary>
    public ShareAccess Access { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }

    private DocumentInvitation() { } // For EF Core

    public DocumentInvitation(Document document, string address, ShareAccess access, Guid invitedByUserId, DateTime now)
    {
        if (invitedByUserId == Guid.Empty)
            throw new ArgumentException("Inviter user id is required", nameof(invitedByUserId));
        Id = Guid.NewGuid();
        DocumentId = document.Id;
        Address = Normalize(address);
        Renew(access, invitedByUserId, now);
    }

    /// <summary>Someone invites the address again: the level, the sender and the time are the new ones.</summary>
    public void Renew(ShareAccess access, Guid invitedByUserId, DateTime now)
    {
        Access = access;
        CreatedByUserId = invitedByUserId;
        CreatedAt = now;
        ExpiresAt = now + Lifetime;
    }

    public static string Normalize(string address) => address.Trim().ToLowerInvariant();
}
