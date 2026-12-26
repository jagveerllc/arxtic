using Arxtic.Application.Documents.Sharing;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// Sets a document's owner and its own review interval (CONTRACTS C12.2 <c>PUT …/documents/{id}/review
/// {ownerUserId, intervalDays}</c>), both as given: a null owner means nobody (nobody is reminded), a null interval
/// the project's default. Owners and Admins only. The owner must be a member of the workspace who edits content
/// (400 otherwise). A new owner of a document that was never verified has its review due at once. A document in the
/// trash can't be changed (409 <c>document-in-trash</c>).
/// </summary>
public sealed record UpdateDocumentReviewCommand(
    string Sub, string WorkspaceSlug, Guid DocumentId, Guid? OwnerUserId, int? IntervalDays) : IRequest<DocumentReviewDetailView>;

public sealed class UpdateDocumentReviewCommandValidator : AbstractValidator<UpdateDocumentReviewCommand>
{
    public UpdateDocumentReviewCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.OwnerUserId).NotEqual(Guid.Empty).When(x => x.OwnerUserId is not null);
        RuleFor(x => x.IntervalDays!.Value)
            .InclusiveBetween(DocumentReview.MinIntervalDays, DocumentReview.MaxIntervalDays)
            .WithName("intervalDays")
            .WithMessage($"A review interval is {DocumentReview.MinIntervalDays} to {DocumentReview.MaxIntervalDays} days")
            .When(x => x.IntervalDays is not null);
    }
}

public sealed class UpdateDocumentReviewCommandHandler(
    IDocumentAccessResolver documentAccess,
    IWorkspaceRepository workspaces,
    IDocumentReviewRepository reviews,
    DocumentShareGrants shares,
    DocumentReviewViews views,
    TimeProvider time) : IRequestHandler<UpdateDocumentReviewCommand, DocumentReviewDetailView>
{
    public async Task<DocumentReviewDetailView> Handle(UpdateDocumentReviewCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.ManageSettings, cancellationToken);
        var document = caller.Document;
        if (document.IsTrashed)
            throw new DocumentInTrashException("Restore the document from the trash before changing its review.");

        var row = await reviews.GetAsync(document.Id, cancellationToken);
        // A new owner must be able to do what they're asked to; the current one may stay while the rest changes.
        if (request.OwnerUserId is { } owner && owner != row?.OwnerUserId)
        {
            var member = await workspaces.GetMemberAsync(caller.Workspace.Id, owner, cancellationToken);
            if (DocumentAccess.Effective(member?.Role, document.Restricted, await shares.GrantAsync(document.Id, owner, cancellationToken))
                != DocumentAccessLevel.Edit)
                throw new RuleException(400, "A document's owner is a member of its workspace who can edit it.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (row is null)
        {
            row = new DocumentReview(document.Id, document.WorkspaceId, now);
            await reviews.AddAsync(row, cancellationToken);
        }
        row.Assign(request.OwnerUserId, request.IntervalDays, now);
        await reviews.SaveChangesAsync(cancellationToken);
        return await views.DetailAsync(document, row, ReviewRules.CanVerify(caller), canAssign: true, cancellationToken);
    }
}
