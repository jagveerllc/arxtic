using Jagveer.Platform.Contracts.Problems;
using System;

namespace Arxtic.Domain.Projects;

public class Project
{
    public Guid Id { get; private set; }

    /// <summary>The workspace that owns the project. Every member of it can see the project.</summary>
    public Guid WorkspaceId { get; private set; }

    public string Name { get; private set; } = string.Empty;
    public string? Description { get; private set; }

    /// <summary>Who created the project (attribution only; access comes from the workspace).</summary>
    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? ArchivedAt { get; private set; }

    private Project() { }

    public Project(string name, Guid workspaceId, Guid createdByUserId, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new RuleException(400, "Project name is required");
        if (name.Length > 200)
            throw new RuleException(400, "Project name must be 200 characters or less");
        if (description is not null && description.Length > 2000)
            throw new RuleException(400, "Project description must be 2000 characters or less");
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (createdByUserId == Guid.Empty)
            throw new ArgumentException("Creator user id is required", nameof(createdByUserId));

        Id = Guid.NewGuid();
        Name = name.Trim();
        Description = description?.Trim();
        WorkspaceId = workspaceId;
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = DateTime.UtcNow;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void UpdateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new RuleException(400, "Project name is required");
        if (name.Length > 200)
            throw new RuleException(400, "Project name must be 200 characters or less");

        Name = name.Trim();
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void UpdateDescription(string? description)
    {
        if (description is not null && description.Length > 2000)
            throw new RuleException(400, "Project description must be 2000 characters or less");

        Description = description?.Trim();
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Archive()
    {
        ArchivedAt = DateTime.UtcNow;
        UpdatedAtUtc = DateTime.UtcNow;
    }

    public void Unarchive()
    {
        ArchivedAt = null;
        UpdatedAtUtc = DateTime.UtcNow;
    }
}
