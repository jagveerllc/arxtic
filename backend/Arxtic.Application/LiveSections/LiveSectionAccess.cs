using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.LiveSections;

/// <summary>The caller and a live section of a document they may act on.</summary>
public sealed record SectionCaller(DocumentCaller Caller, LiveSection Section, Document Document);

/// <summary>
/// Section authorization is its document's (<see cref="DocumentAccess"/>). A section of a document the caller has no access
/// to, or of another workspace than the route's, is not found.
/// </summary>
public static class LiveSectionAccess
{
    public static async Task<SectionCaller> RequireAsync(
        IDocumentAccessResolver resolver,
        ILiveSectionRepository sections,
        string? requesterSub,
        string slug,
        Guid sectionId,
        WorkspacePermission permission,
        CancellationToken cancellationToken)
    {
        const string what = "Live section";
        var section = await sections.GetByIdAsync(sectionId, cancellationToken) ?? throw new RuleException(404, $"{what} not found.");
        var caller = await DocumentAccess.RequireAsync(resolver, requesterSub, slug, section.DocumentId, permission, cancellationToken, what);
        return new SectionCaller(caller, section, caller.Document);
    }

    /// <summary>A trashed document is read-only, and so are its sections.</summary>
    public static void RequireEditable(Document document)
    {
        if (document.IsTrashed)
            throw new Common.ConflictException("Restore the document from the trash before changing its live sections.");
    }
}
