using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>
/// "Needs review" on home: for people who can edit, the workspace's documents outside the trash with a pending
/// suggestion or a stale live section; and for everyone, those they own that are due or overdue for review (CONTRACTS
/// C12.2). Most recently edited first.
/// </summary>
public sealed record ListNeedsReviewQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<DocumentSummaryView>>;

public sealed class ListNeedsReviewQueryValidator : AbstractValidator<ListNeedsReviewQuery>
{
    public ListNeedsReviewQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ListNeedsReviewQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentRepository documents,
    ILiveSectionRepository sections,
    IDocumentReviewRepository reviews,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<ListNeedsReviewQuery, IReadOnlyList<DocumentSummaryView>>
{
    public async Task<IReadOnlyList<DocumentSummaryView>> Handle(ListNeedsReviewQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var wanted = caller.Role.Allows(WorkspacePermission.EditContent)
            ? (await sections.ListDocumentsNeedingReviewAsync(caller.Workspace.Id, cancellationToken)).ToHashSet()
            : [];
        var owned = (await reviews.ListOwnedAsync(caller.Workspace.Id, caller.User.Id, cancellationToken)).ToHashSet();
        if (wanted.Count == 0 && owned.Count == 0)
            return [];
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken, toEdit: true);
        var list = await documents.ListAsync(
            new DocumentListQuery(caller.Workspace.Id, null, null, Trashed: false, hidden, Ids: wanted.Union(owned).ToList()), cancellationToken);
        // Owned documents only while their review is due: a verified one has nothing to ask of its owner.
        return (await views.SummariesAsync(list, cancellationToken))
            .Where(d => wanted.Contains(d.Id) || d.Review is { State: not ReviewState.Verified })
            .ToList();
    }
}
