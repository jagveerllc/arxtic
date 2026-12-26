using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Pipeline;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>A section's latest runs, newest first (at most <see cref="Limit"/>). Any member may read them.</summary>
public sealed record ListSectionRunsQuery(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest<IReadOnlyList<SectionRunView>>
{
    public const int Limit = 50;
}

public sealed class ListSectionRunsQueryValidator : AbstractValidator<ListSectionRunsQuery>
{
    public ListSectionRunsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class ListSectionRunsQueryHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    ISectionRunRepository runs) : IRequestHandler<ListSectionRunsQuery, IReadOnlyList<SectionRunView>>
{
    public async Task<IReadOnlyList<SectionRunView>> Handle(ListSectionRunsQuery request, CancellationToken cancellationToken)
    {
        var (_, section, _) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.Read, cancellationToken);
        return (await runs.ListBySectionAsync(section.Id, ListSectionRunsQuery.Limit, cancellationToken))
            .Select(SectionRunView.From).ToList();
    }
}
