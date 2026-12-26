namespace Arxtic.Domain.Documents;

/// <summary>
/// What a document contains, as the collab service last stored it: the projection JSON (<see cref="Projection"/>),
/// the accepted Markdown and plain text, the live section ids and a word count. The collab service writes it (along
/// with a full-text search vector the API maps but never sets); the API, the worker and the AI layer read it and
/// never parse Yjs.
/// </summary>
public class DocumentProjection
{
    public Guid DocumentId { get; private set; }
    public string StateHash { get; private set; } = string.Empty;

    /// <summary>The projection as JSON; <see cref="Read"/> parses it.</summary>
    public string ProjectionJson { get; private set; } = "{}";

    public string Markdown { get; private set; } = string.Empty;
    public string PlainText { get; private set; } = string.Empty;
    public Guid[] SectionIds { get; private set; } = [];
    public int WordCount { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    private DocumentProjection() { } // For EF Core

    /// <summary>Parses <see cref="ProjectionJson"/>; log <see cref="Projection.Skipped"/> with the document's ID.</summary>
    /// <exception cref="FormatException">The JSON isn't a projection this version understands.</exception>
    public Projection Read() => Projection.Parse(ProjectionJson);
}
