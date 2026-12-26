namespace Arxtic.Domain.Workspaces;

/// <summary>
/// Owns content (projects and everything under them) and membership. A <see cref="WorkspaceKind.Personal"/> workspace
/// belongs to one person; a <see cref="WorkspaceKind.Team"/> has members with roles. Accounts manages both, and this is
/// the app's copy: only a sign-in changes it.
/// </summary>
public class Workspace
{
    public const int MaxSlugLength = 40;

    public Guid Id { get; private set; }

    /// <summary>Its ID in Accounts (<c>ws_…</c>).</summary>
    public string ExternalId { get; private set; } = string.Empty;

    public string Slug { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public WorkspaceKind Kind { get; private set; }

    /// <summary>What the plan includes of this app, stored for work without a token. Null when it doesn't include the app.</summary>
    public string? Plan { get; private set; }

    /// <summary>Goes up in Accounts with every change of the fields above, so an older token never undoes a newer one.</summary>
    public long Revision { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    /// <summary>
    /// When it was found deleted in Accounts: a deleted Team, or the Personal workspace of a deleted account. Its content is
    /// hidden at once.
    /// </summary>
    public DateTime? DeletedAtUtc { get; private set; }

    /// <summary>When the content of a deleted Team was erased.</summary>
    public DateTime? ErasedAtUtc { get; private set; }

    /// <summary>When a moderator hid the profile of its person or Team. None of its public pages opens.</summary>
    public DateTime? HiddenAtUtc { get; private set; }

    public bool IsPersonal => Kind == WorkspaceKind.Personal;
    public bool IsDeleted => DeletedAtUtc is not null;

    private Workspace() { } // For EF Core

    public Workspace(string externalId, WorkspaceKind kind, string name, string slug, string? plan, long revision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        Id = Guid.NewGuid();
        ExternalId = externalId;
        Kind = kind;
        CreatedAtUtc = DateTime.UtcNow;
        Set(name, slug, plan, revision);
    }

    /// <summary>
    /// Whether what Accounts says is news. The same version is applied again, because the slug may have been given away in
    /// between (<see cref="GiveSlugAway"/>). A deleted workspace never comes back.
    /// </summary>
    public bool Takes(long revision) => !IsDeleted && revision >= Revision;

    public void Update(string name, string slug, string? plan, long revision)
    {
        if (Takes(revision))
            Set(name, slug, plan, revision);
    }

    /// <summary>
    /// Accounts gave this workspace's slug to another one, and nobody signed in here since. It gets a slug of its own until
    /// someone does.
    /// </summary>
    public void GiveSlugAway()
    {
        var suffix = "-" + Id.ToString("N")[..8];
        Slug = Slug[..Math.Min(Slug.Length, MaxSlugLength - suffix.Length)] + suffix;
    }

    /// <summary>Hides the workspace for good. Its content is erased next.</summary>
    public void MarkDeleted(DateTime nowUtc) => DeletedAtUtc ??= nowUtc;

    public void MarkErased(DateTime nowUtc) => ErasedAtUtc ??= nowUtc;

    private void Set(string name, string slug, string? plan, long revision)
    {
        Name = name;
        Slug = slug;
        Plan = plan;
        Revision = revision;
    }
}
