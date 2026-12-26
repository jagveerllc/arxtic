using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Personal;

/// <summary>
/// The caller's starred documents in the workspace (CONTRACTS C12.1), outside the trash, most recently starred first:
/// all of them (at most <see cref="DocumentStar.MaxPerWorkspace"/>). Any member, Viewers included.
/// </summary>
public sealed record ListStarredDocumentsQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<DocumentSummaryView>>;

public sealed class ListStarredDocumentsQueryValidator : AbstractValidator<ListStarredDocumentsQuery>
{
    public ListStarredDocumentsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class ListStarredDocumentsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IPersonalDocumentRepository personal,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<ListStarredDocumentsQuery, IReadOnlyList<DocumentSummaryView>>
{
    public async Task<IReadOnlyList<DocumentSummaryView>> Handle(ListStarredDocumentsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        var list = await personal.ListStarredAsync(caller.User.Id, caller.Workspace.Id, hidden, DocumentStar.MaxPerWorkspace, cancellationToken);
        return await views.SummariesAsync(list, cancellationToken);
    }
}

/// <summary>
/// The documents of the workspace the caller opened last (CONTRACTS C12.1), outside the trash, the latest first: at most
/// <see cref="Limit"/> (<see cref="DefaultLimit"/> when omitted, up to <see cref="MaxLimit"/>). Any member.
/// </summary>
public sealed record ListRecentDocumentsQuery(string Sub, string WorkspaceSlug, int? Limit) : IRequest<IReadOnlyList<DocumentSummaryView>>
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;
}

public sealed class ListRecentDocumentsQueryValidator : AbstractValidator<ListRecentDocumentsQuery>
{
    public ListRecentDocumentsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Limit).InclusiveBetween(1, ListRecentDocumentsQuery.MaxLimit).When(x => x.Limit is not null)
            .WithMessage($"limit must be 1 to {ListRecentDocumentsQuery.MaxLimit}.");
    }
}

public sealed class ListRecentDocumentsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IPersonalDocumentRepository personal,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<ListRecentDocumentsQuery, IReadOnlyList<DocumentSummaryView>>
{
    public async Task<IReadOnlyList<DocumentSummaryView>> Handle(ListRecentDocumentsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        var list = await personal.ListRecentAsync(
            caller.User.Id, caller.Workspace.Id, hidden, request.Limit ?? ListRecentDocumentsQuery.DefaultLimit, cancellationToken);
        return await views.SummariesAsync(list, cancellationToken);
    }
}
