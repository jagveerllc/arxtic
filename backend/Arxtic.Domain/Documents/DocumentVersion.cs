namespace Arxtic.Domain.Documents;

/// <summary>Why a version was recorded.</summary>
public enum DocumentVersionReason
{
    Auto,
    Named,
    BeforeAi,
    AfterAi,
    Restore,
    Import,
    Created,

    /// <summary>A weekly report (CONTRACTS C12.4), whose summary says where the document changed since the last one.</summary>
    Report
}

/// <summary>
/// A saved state of a document in its history. The collab service records versions (numbering them per document);
/// the API reads them.
/// </summary>
public class DocumentVersion
{
    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }

    /// <summary>1, 2, 3, ... per document.</summary>
    public int Number { get; private set; }

    public byte[] State { get; private set; } = [];

    /// <summary>The full ProseMirror JSON.</summary>
    public string ContentJson { get; private set; } = "{}";

    /// <summary>The accepted view as Markdown.</summary>
    public string Markdown { get; private set; } = string.Empty;

    public DocumentVersionReason Reason { get; private set; }
    public string? Name { get; private set; }
    public string? Summary { get; private set; }

    /// <summary>The people whose collab connections edited the document in this version's window.</summary>
    public Guid[] EditorUserIds { get; private set; } = [];

    /// <summary>The suggestion whose acceptance recorded this version (<see cref="DocumentVersionReason.BeforeAi"/> and <see cref="DocumentVersionReason.AfterAi"/>).</summary>
    public Guid? SuggestionId { get; private set; }

    public DateTime CreatedAt { get; private set; }

    private DocumentVersion() { } // For EF Core
}
