using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>A document's live sections, detached ones included, oldest first. Any member may read them.</summary>
public sealed record ListLiveSectionsQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<IReadOnlyList<LiveSectionView>>;

public sealed class ListLiveSectionsQueryValidator : AbstractValidator<ListLiveSectionsQuery>
{
    public ListLiveSectionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class ListLiveSectionsQueryHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    LiveSectionViewBuilder views) : IRequestHandler<ListLiveSectionsQuery, IReadOnlyList<LiveSectionView>>
{
    public async Task<IReadOnlyList<LiveSectionView>> Handle(ListLiveSectionsQuery request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);
        return await views.ViewsAsync(await sections.ListByDocumentAsync(document.Id, cancellationToken), cancellationToken);
    }
}
