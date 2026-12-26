using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Queries;

/// <summary>One document of the workspace, in the trash or not, with the caller's access.</summary>
public sealed record GetDocumentQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<DocumentView>;

public sealed class GetDocumentQueryValidator : AbstractValidator<GetDocumentQuery>
{
    public GetDocumentQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class GetDocumentQueryHandler(
    IDocumentAccessResolver documentAccess,
    DocumentViewBuilder views) : IRequestHandler<GetDocumentQuery, DocumentView>
{
    public async Task<DocumentView> Handle(GetDocumentQuery request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.Read, cancellationToken);
        return await views.ViewAsync(document, caller.Level, cancellationToken);
    }
}
