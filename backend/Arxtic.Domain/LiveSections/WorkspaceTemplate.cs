using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Domain.LiveSections;

/// <summary>
/// A template someone made from a document of their workspace (CONTRACTS C14.1, "Save as template"): the document's
/// accepted text as ProseMirror JSON, its live sections' settings as template sections (each keyed by the ID of the
/// section it was made from, which is also what the text's <c>liveSection</c> nodes say), its brief, and a name and a
/// description for the gallery. Members of the workspace create documents from it like from a built-in template; it
/// belongs to the workspace, so it stays when the person who made it leaves.
/// </summary>
public class WorkspaceTemplate
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;

    /// <summary>The most templates one workspace keeps.</summary>
    public const int MaxPerWorkspace = 100;

    /// <summary>The largest content a template holds (its JSON, in UTF-8 bytes): a long document, without its images' bytes.</summary>
    public const int MaxContentBytes = 4 * 1024 * 1024;

    /// <summary>What a template's key starts with in <c>templateKey</c> and the gallery, before its ID.</summary>
    public const string KeyPrefix = "workspace:";

    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public string? Brief { get; private set; }

    /// <summary>The document's reader view as ProseMirror JSON, its images on files of the workspace.</summary>
    public string Content { get; private set; } = "{}";

    /// <summary>The template sections as JSON (C14's <c>sections</c>, each <c>ref</c> a section ID of the content).</summary>
    public string Sections { get; private set; } = "[]";

    /// <summary>The document it was made from (it may be gone since); the gallery doesn't show it.</summary>
    public Guid? SourceDocumentId { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private WorkspaceTemplate()
    {
    }

    public WorkspaceTemplate(
        Guid workspaceId, string name, string? description, string? brief, string content, string sections, Guid? sourceDocumentId,
        Guid createdByUserId, DateTime now)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required", nameof(workspaceId));
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(sections))
            throw new RuleException(400, "A template needs its content and sections");
        Id = Guid.NewGuid();
        WorkspaceId = workspaceId;
        Brief = string.IsNullOrWhiteSpace(brief) ? null : brief;
        Content = content;
        Sections = sections;
        SourceDocumentId = sourceDocumentId;
        CreatedByUserId = createdByUserId;
        CreatedAt = now;
        Describe(name, description, now);
    }

    /// <summary>The template's content and sections, once what it shows is copied.</summary>
    public void SetContent(string content, string sections)
    {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(sections))
            throw new RuleException(400, "A template needs its content and sections");
        Content = content;
        Sections = sections;
    }

    /// <summary>The key a create request names it by: <c>workspace:&lt;id&gt;</c>.</summary>
    public string Key => KeyOf(Id);

    public static string KeyOf(Guid id) => KeyPrefix + id.ToString("D");

    /// <summary>The template ID in a <c>workspace:&lt;id&gt;</c> key, or null for any other key.</summary>
    public static Guid? IdFromKey(string? key) =>
        key is not null && key.StartsWith(KeyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(key[KeyPrefix.Length..], "D", out var id)
            ? id
            : null;

    /// <summary>A new name and description (trimmed, on one line; the description may be empty).</summary>
    public void Describe(string name, string? description, DateTime now)
    {
        var cleanName = OneLine(name);
        if (cleanName.Length == 0 || cleanName.Length > MaxNameLength)
            throw new RuleException(400, $"A template's name is 1 to {MaxNameLength} characters");
        var cleanDescription = (description ?? string.Empty).Trim();
        if (cleanDescription.Length > MaxDescriptionLength)
            throw new RuleException(400, $"A template's description is at most {MaxDescriptionLength} characters");
        Name = cleanName;
        Description = cleanDescription;
        UpdatedAt = now;
    }

    private static string OneLine(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>A workspace template as the gallery lists it: everything but its content.</summary>
public sealed record WorkspaceTemplateSummary(
    Guid Id, string Name, string Description, string Sections, Guid CreatedByUserId, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>A workspace's own templates (C14.1).</summary>
public interface IWorkspaceTemplateRepository
{
    /// <summary>The workspace's templates, newest first, without their content.</summary>
    Task<IReadOnlyList<WorkspaceTemplateSummary>> ListAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    /// <summary>One template of the workspace, tracked; null when it isn't the workspace's.</summary>
    Task<WorkspaceTemplate?> GetAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken = default);

    Task<int> CountAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task AddAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default);

    Task DeleteAsync(WorkspaceTemplate template, CancellationToken cancellationToken = default);

    /// <summary>Every template of a workspace, when the workspace's content is erased.</summary>
    Task<int> DeleteByWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
