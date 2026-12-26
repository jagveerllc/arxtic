namespace Arxtic.Domain.Users;

/// <summary>A person, as Accounts knows them. Each sign-in brings their name, email and picture up to date.</summary>
public class User
{
    public Guid Id { get; private set; }

    /// <summary>Their ID in Accounts (<c>sub</c>). Everything else can change.</summary>
    public string Sub { get; private set; } = string.Empty;

    public string? Name { get; private set; }
    public string? Email { get; private set; }

    /// <summary>Only a verified email finds the person when someone shares a document by email (CONTRACTS C16.4).</summary>
    public bool EmailVerified { get; private set; }

    public string? PictureUrl { get; private set; }

    /// <summary>
    /// When Accounts made the list of workspaces that this person's memberships are from. An older list changes nothing.
    /// </summary>
    public DateTimeOffset? WorkspacesAt { get; private set; }

    /// <summary>When they last had their notifications in front of them: only newer ones count as new (CONTRACTS C23.2).</summary>
    public DateTime? NotificationsSeenAt { get; private set; }

    /// <summary>Emails told them of the notifications that came up to here (CONTRACTS C23.3).</summary>
    public DateTime? NotificationsMailedAt { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    /// <summary>What to call them where others see it.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Someone" : Name;

    private User() { } // For EF Core

    public User(string sub, string? name, string? email, string? pictureUrl = null, bool emailVerified = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sub);
        Id = Guid.NewGuid();
        Sub = sub;
        CreatedAtUtc = DateTime.UtcNow;
        Update(name, email, emailVerified, pictureUrl);
    }

    /// <summary>What a token doesn't say stays as it was. A new email is as verified as the token says.</summary>
    public void Update(string? name, string? email, bool emailVerified, string? pictureUrl)
    {
        Name = name ?? Name;
        PictureUrl = pictureUrl ?? PictureUrl;
        if (string.IsNullOrWhiteSpace(email))
            return;
        Email = email;
        EmailVerified = emailVerified;
    }
}
