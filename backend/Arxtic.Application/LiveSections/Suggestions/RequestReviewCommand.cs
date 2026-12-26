using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// Someone who reads the document asks for its waiting changes to be reviewed (CONTRACTS C12): a <c>ReviewRequested</c>
/// notification to <see cref="ResponsiblePeople"/>. Asked again, an unread one is refreshed. 409 when nothing waits.
/// </summary>
public sealed record RequestReviewCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class RequestReviewCommandValidator : AbstractValidator<RequestReviewCommand>
{
    public RequestReviewCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class RequestReviewCommandHandler(
    IDocumentAccessResolver documentAccess,
    ISuggestionRepository suggestions,
    ILiveSectionRepository sections,
    ResponsiblePeople responsible,
    NotificationSender sender) : IRequestHandler<RequestReviewCommand>
{
    public async Task Handle(RequestReviewCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        var document = caller.Document;
        var waiting = (await suggestions.ListByDocumentAsync(document.Id, SuggestionStatus.Pending, cancellationToken))
            .Where(s => s.Blocks.Count > 0).ToList();
        if (document.IsTrashed || waiting.Count == 0)
            throw new RuleException(409, "No changes are waiting in this document.");

        var makers = (await sections.ListByIdsAsync(waiting.Select(s => s.SectionId).OfType<Guid>().ToHashSet(), cancellationToken))
            .Select(s => s.CreatedByUserId);
        var people = await responsible.OfAsync(document, makers, cancellationToken);
        await sender.TrySendAsync(people.Where(to => to != caller.User.Id).Select(to => new NotificationDraft(
            document.WorkspaceId, to, NotificationKind.ReviewRequested, NotificationSubject.Document(document.Id),
            $"{UserRef.From(caller.User).Name} asks for a review of {document.Title}",
            waiting.Count == 1 ? "1 change is waiting." : $"{waiting.Count} changes are waiting.",
            ActorUserId: caller.User.Id)).ToList(), cancellationToken);
    }
}
