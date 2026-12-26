using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's link kinds: <see cref="Signed"/> opens it for signed-in people who redeem it; <see cref="Public"/> is
/// its public page, readable without signing in.
/// </summary>
public enum LinkKind
{
    Signed,
    Public
}

/// <summary>
/// A link to a document (CONTRACTS C16.2, C21): the Signed link ("signed-in people with the link can view or comment")
/// or the public page. A document has at most one live (unrevoked) link of each kind. Revoking keeps the row, so the
/// token is never reused; a new link always gets a new token. An expired link counts as gone: it opens nothing, and
/// turning it on again makes a new one. <see cref="SettingsVersion"/> rises on every change (the public page's ETag
/// includes it). The token is found by its hash and stored encrypted, so a copy of the database opens
/// nothing (C16.2).
/// </summary>
public class DocumentLink
{
    /// <summary>Room for <see cref="StoredToken"/>: an encrypted token is about 110 characters.</summary>
    public const int StoredTokenMaxLength = 200;

    /// <summary>A SHA-256 in hex.</summary>
    public const int TokenHashLength = 64;

    /// <summary>The longest an expiry may be ahead (C16.5 <c>invalid-expiry</c>).</summary>
    public static readonly TimeSpan MaxExpiry = TimeSpan.FromDays(365);

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public LinkKind Kind { get; private set; }

    /// <summary>
    /// The secret part of the URL: the token itself on a new link, and once the repository adds it encrypted with
    /// <c>App:SigningSecret</c> (C33.2, so the share dialog can show the URL again).
    /// </summary>
    public string StoredToken { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the token in lower-case hex: how a URL finds its link.</summary>
    public string TokenHash { get; private set; } = string.Empty;

    /// <summary>What redeeming grants; always View for a public page.</summary>
    public ShareAccess Access { get; private set; }

    /// <summary>Public pages only: whether the page lists its live sections' sources.</summary>
    public bool ShowCitations { get; private set; }

    /// <summary>Public pages only: whether a live section says that a change to it waits for review.</summary>
    public bool ShowWaiting { get; private set; }

    public DateTime? ExpiresAt { get; private set; }

    /// <summary>When the expiry sweep closed the connections the expired link had opened.</summary>
    public DateTime? ExpiryProcessedAt { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }
    public DateTime? RevokedAt { get; private set; }
    public int SettingsVersion { get; private set; }

    public bool IsRevoked => RevokedAt is not null;

    private DocumentLink() { } // For EF Core

    private DocumentLink(
        Document document, LinkKind kind, string token, string tokenHash, ShareAccess access, DateTime? expiresAt, Guid createdByUserId, DateTime now)
    {
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));
        Id = Guid.NewGuid();
        DocumentId = document.Id;
        WorkspaceId = document.WorkspaceId;
        Kind = kind;
        StoredToken = token;
        TokenHash = tokenHash;
        Access = access;
        ExpiresAt = ValidExpiry(expiresAt, now);
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        UpdatedAt = now;
        SettingsVersion = 1;
    }

    public static DocumentLink Signed(
        Document document, string token, string tokenHash, ShareAccess access, DateTime? expiresAt, Guid createdByUserId, DateTime now) =>
        new(document, LinkKind.Signed, token, tokenHash, access, expiresAt, createdByUserId, now);

    public static DocumentLink PublicPage(
        Document document, string token, string tokenHash, bool showCitations, bool showWaiting, DateTime? expiresAt, Guid createdByUserId, DateTime now) =>
        new(document, LinkKind.Public, token, tokenHash, ShareAccess.View, expiresAt, createdByUserId, now) { ShowCitations = showCitations, ShowWaiting = showWaiting };

    /// <summary>Not revoked and not expired at <paramref name="now"/>.</summary>
    public bool IsActiveAt(DateTime now) => RevokedAt is null && (ExpiresAt is not { } expires || expires > now);

    public bool IsExpiredAt(DateTime now) => ExpiresAt is { } expires && expires <= now;

    /// <summary>Changes the Signed link's access and expiry.</summary>
    public void Change(ShareAccess access, DateTime? expiresAt, DateTime now)
    {
        if (Kind != LinkKind.Signed)
            throw new InvalidOperationException("A public page is always View");
        ExpiresAt = ValidExpiry(expiresAt, now);
        Access = access;
        Touch(now);
    }

    /// <summary>Changes what the public page shows around its content, and its expiry.</summary>
    public void ChangePage(bool showCitations, bool showWaiting, DateTime? expiresAt, DateTime now)
    {
        if (Kind != LinkKind.Public)
            throw new InvalidOperationException("Not a public page");
        ExpiresAt = ValidExpiry(expiresAt, now);
        ShowCitations = showCitations;
        ShowWaiting = showWaiting;
        Touch(now);
    }

    /// <summary>Turns the link off for good. An expiry not yet swept counts as handled: revoking closes more.</summary>
    public void Revoke(DateTime now)
    {
        if (RevokedAt is not null)
            return;
        RevokedAt = now;
        if (IsExpiredAt(now))
            ExpiryProcessedAt ??= now;
        Touch(now);
    }

    public void MarkExpiryProcessed(DateTime now) => ExpiryProcessedAt = now;

    /// <summary>Stores the token encrypted; its hash stays.</summary>
    public void SealToken(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted) || encrypted == StoredToken || encrypted.Length > StoredTokenMaxLength)
            throw new ArgumentException("Not an encrypted token", nameof(encrypted));
        StoredToken = encrypted;
    }

    /// <exception cref="ArgumentOutOfRangeException">In the past, or more than <see cref="MaxExpiry"/> ahead.</exception>
    public static DateTime? ValidExpiry(DateTime? expiresAt, DateTime now)
    {
        if (expiresAt is not { } expires)
            return null;
        expires = expires.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : expires.ToUniversalTime();
        if (expires <= now || expires > now + MaxExpiry)
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "An expiry must be in the future and at most 365 days ahead.");
        return expires;
    }

    private void Touch(DateTime now)
    {
        UpdatedAt = now;
        SettingsVersion++;
    }
}
