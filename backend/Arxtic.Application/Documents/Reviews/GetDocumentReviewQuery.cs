using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// A document's review (CONTRACTS C12.2 <c>GET /api/workspaces/{slug}/documents/{id}/review</c>), for its workspace's
/// members: the state, the intervals, the newest verifications, and whether the caller may verify (editors) or set the
/// owner and interval (Owners and Admins). Guests see the state on the document alone.
/// </summary>
public sealed record GetDocumentReviewQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<DocumentReviewDetailView>;

public sealed class GetDocumentReviewQueryValidator : AbstractValidator<GetDocumentReviewQuery>
{
    public GetDocumentReviewQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class GetDocumentReviewQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentReviewRepository reviews,
    DocumentReviewViews views) : IRequestHandler<GetDocumentReviewQuery, DocumentReviewDetailView>
{
    public async Task<DocumentReviewDetailView> Handle(GetDocumentReviewQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        var row = await reviews.GetAsync(caller.Document.Id, cancellationToken);
        return await views.DetailAsync(caller.Document, row, ReviewRules.CanVerify(caller), ReviewRules.CanAssign(caller), cancellationToken);
    }
}

/// <summary>Who may do what with a document's review (CONTRACTS C12.2).</summary>
public static class ReviewRules
{
    /// <summary>Members who edit it (Members and above, outside the trash); never a guest.</summary>
    public static bool CanVerify(DocumentCaller caller) =>
        caller.Role is { } role && role.Allows(WorkspacePermission.EditContent) && caller.CanEdit && !caller.Document.IsTrashed;

    /// <summary>Owners and Admins, outside the trash.</summary>
    public static bool CanAssign(DocumentCaller caller) =>
        caller.Role is { } role && role.Allows(WorkspacePermission.ManageSettings) && !caller.Document.IsTrashed;
}
