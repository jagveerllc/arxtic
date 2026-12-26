using Arxtic.Domain.Documents;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Search;

/// <summary>A block of a document as people read it: its ID, type, Markdown and plain text (the accepted view, C5).</summary>
public sealed record TextBlock(string Id, string Type, string Markdown, string Text)
{
    public bool IsHeading => Type == "heading";
}

/// <summary>What a document says now.</summary>
public sealed record DocumentText(Guid Id, Guid ProjectId, string Title, DateTime EditedAt, IReadOnlyList<TextBlock> Blocks)
{
    public Guid? EditedBy { get; init; }
}

/// <summary>
/// Reads what a document says, from its stored projection: the accepted view, so pending insertions are left out. So are
/// blocks without text, and an embedded section (C42), which is never read through the document that shows it.
/// </summary>
public sealed class DocumentReader(IDocumentRepository documents, ILogger<DocumentReader> logger)
{
    /// <summary>The document, or null when it can't be read now (trashed, deleted, never projected).</summary>
    public async Task<DocumentText?> ReadAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (await documents.GetByIdAsync(documentId, cancellationToken) is not { IsTrashed: false } document)
            return null;
        try
        {
            if (await documents.GetProjectionAsync(document.Id, cancellationToken) is not { } projection)
                return null;
            var blocks = projection.Blocks
                .Where(b => !b.IsEmbed && !string.IsNullOrWhiteSpace(b.Text))
                .Select(b => new TextBlock(b.Id, b.Type, b.Markdown, b.Text))
                .ToList();
            return new DocumentText(document.Id, document.ProjectId, document.Title, document.LastEditedAt ?? document.UpdatedAt, blocks)
            {
                EditedBy = document.LastEditedByUserId
            };
        }
        catch (FormatException ex)
        {
            logger.LogWarning("Skipping document {DocumentId}: its projection can't be read ({Message})", document.Id, ex.Message);
            return null;
        }
    }
}
