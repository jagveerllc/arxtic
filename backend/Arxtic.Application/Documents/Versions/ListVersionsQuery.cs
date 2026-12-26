using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Versions;

/// <summary>A document's versions, newest first, for any member (in the trash too).</summary>
public sealed record ListVersionsQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<IReadOnlyList<VersionView>>;

public sealed class ListVersionsQueryValidator : AbstractValidator<ListVersionsQuery>
{
    public ListVersionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class ListVersionsQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentVersionRepository versions,
    VersionViewBuilder views) : IRequestHandler<ListVersionsQuery, IReadOnlyList<VersionView>>
{
    public async Task<IReadOnlyList<VersionView>> Handle(ListVersionsQuery request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);
        return await views.ViewsAsync(await versions.ListByDocumentAsync(document.Id, cancellationToken), cancellationToken);
    }
}

/// <summary>Bounded MCP page with the same document access check as the full editor history.</summary>
public sealed record ListVersionSummariesQuery(string Sub, string WorkspaceSlug, Guid DocumentId, int? BeforeNumber)
    : IRequest<IReadOnlyList<DocumentVersionSummary>>
{
    public const int PageSize = 100;
}

public sealed class ListVersionSummariesQueryHandler(IDocumentAccessResolver documentAccess, IDocumentVersionRepository versions)
    : IRequestHandler<ListVersionSummariesQuery, IReadOnlyList<DocumentVersionSummary>>
{
    public async Task<IReadOnlyList<DocumentVersionSummary>> Handle(ListVersionSummariesQuery request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        return await versions.ListSummariesAsync(document.Id, request.BeforeNumber, ListVersionSummariesQuery.PageSize + 1, cancellationToken);
    }
}
