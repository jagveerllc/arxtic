using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;

namespace Arxtic.Application.LiveSections.Notifications;

/// <summary>
/// Who is told that something in a document needs a person (CONTRACTS C23.1): its owner; without one who can edit, the
/// people who made it and the parts in question; and when none of them can edit any more, the workspace's Owners and
/// Admins. So a notice always reaches someone who can act on it.
/// </summary>
public sealed class ResponsiblePeople(IWorkspaceRepository workspaces, IDocumentReviewRepository reviews, DocumentShareGrants shares)
{
    /// <param name="creators">Who made the parts in question (a live section), next to the document's creator.</param>
    public async Task<IReadOnlyList<Guid>> OfAsync(Document document, IEnumerable<Guid> creators, CancellationToken cancellationToken)
    {
        var grants = document.Restricted ? await shares.ByPersonAsync(document.Id, cancellationToken) : null;
        var editors = (await workspaces.ListMembersAsync(document.WorkspaceId, cancellationToken))
            .Where(m => DocumentAccess.Effective(m.Role, document.Restricted, grants?.GetValueOrDefault(m.UserId)) == DocumentAccessLevel.Edit)
            .ToList();
        if ((await reviews.GetAsync(document.Id, cancellationToken))?.OwnerUserId is { } owner && editors.Any(m => m.UserId == owner))
            return [owner];
        var made = creators.Append(document.CreatedByUserId).ToHashSet();
        var people = editors.Where(m => made.Contains(m.UserId)).ToList();
        if (people.Count == 0)
            people = editors.Where(m => m.Role is WorkspaceRole.Owner or WorkspaceRole.Admin).ToList();
        return people.Select(m => m.UserId).ToList();
    }
}
