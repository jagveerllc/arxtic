using Arxtic.Application.Collaboration;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// A document's suggestions, newest first, optionally of one status. Pending ones need Comment level or more (C16.1):
/// Viewers see the document without pending suggestions, so they get only resolved ones. People's pending suggestions
/// follow the document's stored projection first (C20.4). <see cref="WorkspaceSlug"/> is null on a route outside the
/// workspace.
/// </summary>
public sealed record ListSuggestionsQuery(string Sub, string? WorkspaceSlug, Guid DocumentId, SuggestionStatus? Status)
    : IRequest<IReadOnlyList<SuggestionView>>;

public sealed class ListSuggestionsQueryValidator : AbstractValidator<ListSuggestionsQuery>
{
    public ListSuggestionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListSuggestionsQueryHandler(
    IDocumentAccessResolver resolver,
    IDocumentRepository documents,
    ISuggestionRepository suggestions,
    PersonSuggestions people,
    SuggestionViewBuilder views) : IRequestHandler<ListSuggestionsQuery, IReadOnlyList<SuggestionView>>
{
    public async Task<IReadOnlyList<SuggestionView>> Handle(ListSuggestionsQuery request, CancellationToken cancellationToken)
    {
        var caller = await CollaborationAccess.RequireAsync(
            resolver, request.Sub, request.WorkspaceSlug, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var list = await suggestions.ListByDocumentAsync(caller.Document.Id, request.Status, cancellationToken);
        if (caller.Level < DocumentAccessLevel.Comment)
            list = list.Where(s => !s.IsPending).ToList();
        else if (list.Any(s => s.IsPending && s.AuthorKind == SuggestionAuthorKind.Person)
                 && await documents.GetProjectionAsync(caller.Document.Id, cancellationToken) is { } projection)
            await people.FollowAsync(caller.Document, list, projection, notify: true, cancellationToken);
        return await views.ViewsAsync(list, cancellationToken);
    }
}
