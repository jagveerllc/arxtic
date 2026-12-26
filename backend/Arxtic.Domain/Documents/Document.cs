using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.Documents;

/// <summary>
/// A document's metadata: where it lives, its title and brief, and whether it is in the trash. The content is a Yjs
/// document that the collab service keeps (<see cref="DocumentState"/>) and describes in a
/// <see cref="DocumentProjection"/>. The API writes this row; the collab service only updates
/// <see cref="LastEditedAt"/> and <see cref="LastEditedByUserId"/>.
/// </summary>
public class Document
{
    public const int MaxTitleLength = 200;
    public const int MaxBriefLength = 2000;
    public const int MaxTemplateKeyLength = 100;

    public Guid Id { get; private set; }

    /// <summary>The workspace that owns the document. Every member of it can see the document, unless it is <see cref="Restricted"/>.</summary>
    public Guid WorkspaceId { get; private set; }

    /// <summary>The project the document is filed in, in the same workspace.</summary>
    public Guid ProjectId { get; private set; }

    public string Title { get; private set; } = string.Empty;

    /// <summary>What the whole document is for, its audience and its tone. Every live section's run sees it.</summary>
    public string? Brief { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }

    /// <summary>When the metadata (title, brief, project, trash) last changed.</summary>
    public DateTime UpdatedAt { get; private set; }

    /// <summary>
    /// When someone last changed the content: set by the API on creation (and later on restores, imports and
    /// accepted changes), and by the collab service when it stores a connected user's edits.
    /// </summary>
    public DateTime? LastEditedAt { get; private set; }

    public Guid? LastEditedByUserId { get; private set; }

    /// <summary>Only its workspace's Owners and Admins and the people it is shared with have access (CONTRACTS C16.1).</summary>
    public bool Restricted { get; private set; }

    /// <summary>When the document was moved to the trash; null while it isn't there.</summary>
    public DateTime? DeletedAt { get; private set; }

    /// <summary>The built-in template the document was created from, if any.</summary>
    public string? TemplateKey { get; private set; }

    /// <summary>Durable, irreversible claim. A later permanent delete resumes interrupted cleanup.</summary>
    public bool Purging { get; private set; }

    /// <summary>When a moderator hid its public page. No page of it opens until they show it again, a new one neither.</summary>
    public DateTime? PageHiddenAt { get; private set; }

    public bool IsTrashed => DeletedAt is not null;

    private Document() { } // For EF Core

    /// <param name="id">The document's id when it must be known first (an archive import links to it); otherwise a new one.</param>
    public Document(Guid workspaceId, Guid projectId, string title, Guid createdByUserId, string? templateKey = null, Guid? id = null)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required", nameof(projectId));
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));
        if (templateKey is not null && (templateKey.Length == 0 || templateKey.Length > MaxTemplateKeyLength))
            throw new RuleException(400, $"Template key must be 1 to {MaxTemplateKeyLength} characters");

        var now = DateTime.UtcNow;
        Id = id is { } given && given != Guid.Empty ? given : Guid.NewGuid();
        WorkspaceId = workspaceId;
        ProjectId = projectId;
        Title = ValidTitle(title);
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        UpdatedAt = now;
        LastEditedAt = now;
        LastEditedByUserId = createdByUserId;
        TemplateKey = templateKey;
    }

    public void Rename(string title)
    {
        Title = ValidTitle(title);
        Touch();
    }

    /// <summary>Sets the brief; null or blank clears it.</summary>
    public void SetBrief(string? brief)
    {
        brief = string.IsNullOrWhiteSpace(brief) ? null : brief.Trim();
        if (brief is not null && brief.Length > MaxBriefLength)
            throw new RuleException(400, $"Brief must be {MaxBriefLength} characters or less");
        Brief = brief;
        Touch();
    }

    /// <summary>Files the document in another project. The caller checks the project is in the same workspace.</summary>
    public void MoveTo(Guid projectId)
    {
        if (projectId == Guid.Empty)
            throw new ArgumentException("Project id is required", nameof(projectId));
        ProjectId = projectId;
        Touch();
    }

    public void SetRestricted(bool restricted)
    {
        Restricted = restricted;
        Touch();
    }

    /// <summary>Records a content change the API made on someone's behalf.</summary>
    public void MarkEdited(Guid userId)
    {
        LastEditedAt = DateTime.UtcNow;
        LastEditedByUserId = userId;
    }

    public void MoveToTrash(DateTime now)
    {
        if (IsTrashed)
            return;
        DeletedAt = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// Claims the trashed document for permanent deletion. <see cref="UpdatedAt"/> records the claim, so a purge that
    /// stopped can be found and finished later (<c>DocumentPurgeSweep</c>).
    /// </summary>
    public void BeginPurge(DateTime now)
    {
        if (!IsTrashed)
            throw new RuleException(409, "Only a document in the trash can be deleted for good.");
        Purging = true;
        UpdatedAt = now;
    }

    public void RestoreFromTrash(DateTime now)
    {
        if (Purging)
            throw new RuleException(409, "This document is being deleted already.");
        if (!IsTrashed)
            return;
        DeletedAt = null;
        UpdatedAt = now;
    }

    private void Touch() => UpdatedAt = DateTime.UtcNow;

    private static string ValidTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new RuleException(400, "Title is required");
        title = title.Trim();
        if (title.Length > MaxTitleLength)
            throw new RuleException(400, $"Title must be {MaxTitleLength} characters or less");
        return title;
    }
}
