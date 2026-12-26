using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>One live section of the workspace. Any member may read it.</summary>
public sealed record GetLiveSectionQuery(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest<LiveSectionView>;

public sealed class GetLiveSectionQueryValidator : AbstractValidator<GetLiveSectionQuery>
{
    public GetLiveSectionQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class GetLiveSectionQueryHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    LiveSectionViewBuilder views) : IRequestHandler<GetLiveSectionQuery, LiveSectionView>
{
    public async Task<LiveSectionView> Handle(GetLiveSectionQuery request, CancellationToken cancellationToken)
    {
        var (_, section, _) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.Read, cancellationToken);
        return await views.ViewAsync(section, cancellationToken);
    }
}
