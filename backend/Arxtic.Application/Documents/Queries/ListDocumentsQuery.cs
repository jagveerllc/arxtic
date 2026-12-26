using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts;
using MediatR;

namespace Arxtic.Application.Documents.Queries;

/// <summary>
/// The workspace's documents: optionally one project's, optionally those whose title contains <see cref="Query"/>,
/// and either the trash (<see cref="Deleted"/>) or everything else. Most recently edited first; with
/// <see cref="Limit"/> only that many, so home and the pickers don't read the whole workspace.
/// </summary>
public sealed record ListDocumentsQuery(
    string Sub,
    string WorkspaceSlug,
    Guid? ProjectId,
    string? Query,
    bool Deleted,
    int? Limit = null) : IRequest<IReadOnlyList<DocumentSummaryView>>;

public sealed class ListDocumentsQueryValidator : AbstractValidator<ListDocumentsQuery>
{
    public ListDocumentsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Query).MaximumLength(Document.MaxTitleLength).When(x => x.Query is not null);
        RuleFor(x => x.Limit).InclusiveBetween(1, MaxLimit).When(x => x.Limit is not null)
            .WithMessage($"limit must be 1 to {MaxLimit}.");
    }

    /// <summary>The most one page may ask for.</summary>
    public const int MaxLimit = 200;
}

public sealed class ListDocumentsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentRepository documents,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<ListDocumentsQuery, IReadOnlyList<DocumentSummaryView>>
{
    public async Task<IReadOnlyList<DocumentSummaryView>> Handle(ListDocumentsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);

        // A project of another workspace simply matches nothing.
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        var list = await documents.ListAsync(
            new DocumentListQuery(caller.Workspace.Id, request.ProjectId, request.Query, request.Deleted, hidden, request.Limit),
            cancellationToken);
        return await views.SummariesAsync(list, cancellationToken);
    }
}

/// <summary>The same list, or one project's, a page at a time and without the trash: for assistants.</summary>
public sealed record PageDocumentsQuery(string Sub, string WorkspaceSlug, Guid? ProjectId, string? Cursor, int? Limit)
    : IRequest<ListPage<DocumentSummaryView>>;

public sealed class PageDocumentsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentRepository documents,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<PageDocumentsQuery, ListPage<DocumentSummaryView>>
{
    public async Task<ListPage<DocumentSummaryView>> Handle(PageDocumentsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var page = await documents.ListPageAsync(
            new DocumentListQuery(
                caller.Workspace.Id, request.ProjectId, TitleContains: null, Trashed: false, await shares.HiddenFromAsync(caller, cancellationToken)),
            request.Cursor, request.Limit, cancellationToken);
        return page.With(await views.SummariesAsync(page.Items, cancellationToken));
    }
}
