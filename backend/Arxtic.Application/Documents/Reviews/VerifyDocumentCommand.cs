using Arxtic.Application.Documents.Sharing;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// Verifies a document (CONTRACTS C12.2 <c>POST …/documents/{id}/review/verify {note?}</c>): the caller, a member who
/// edits it, checked it and says it is right now. The next review is due an interval from now, the check (with its
/// optional note) goes in the history, and the owner's unread review reminders about it are marked read. A document in
/// the trash can't be verified (409 <c>document-in-trash</c>).
/// </summary>
public sealed record VerifyDocumentCommand(string Sub, string WorkspaceSlug, Guid DocumentId, string? Note) : IRequest<DocumentReviewDetailView>;

public sealed class VerifyDocumentCommandValidator : AbstractValidator<VerifyDocumentCommand>
{
    public VerifyDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Note!).Must(n => n.Trim().Length <= DocumentVerification.MaxNoteLength)
            .WithMessage($"A note is {DocumentVerification.MaxNoteLength} characters or less")
            .When(x => x.Note is not null);
    }
}

public sealed class VerifyDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentReviewRepository reviews,
    INotificationRepository notifications,
    DocumentReviewViews views,
    TimeProvider time) : IRequestHandler<VerifyDocumentCommand, DocumentReviewDetailView>
{
    public async Task<DocumentReviewDetailView> Handle(VerifyDocumentCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        var document = caller.Document;
        if (document.IsTrashed)
            throw new DocumentInTrashException("Restore the document from the trash before verifying it.");
        if (!ReviewRules.CanVerify(caller))
            throw new RuleException(403, "Only members who edit the document can verify it.");

        var now = time.GetUtcNow().UtcDateTime;
        var row = await reviews.GetAsync(document.Id, cancellationToken);
        if (row is null)
        {
            row = new DocumentReview(document.Id, document.WorkspaceId, now);
            await reviews.AddAsync(row, cancellationToken);
        }
        await reviews.AddVerificationAsync(row.Verify(caller.User.Id, request.Note, now), cancellationToken);
        await reviews.SaveChangesAsync(cancellationToken);
        await notifications.MarkReadAsync(NotificationSubject.Document(document.Id), [NotificationKind.ReviewDue], now, cancellationToken);

        return await views.DetailAsync(document, row, canVerify: true, ReviewRules.CanAssign(caller), cancellationToken);
    }
}
