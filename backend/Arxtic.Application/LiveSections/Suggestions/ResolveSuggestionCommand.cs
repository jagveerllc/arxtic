using Arxtic.Application.Collaboration;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.LiveSections;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>
/// Accepts (or rejects) a suggestion, or with <see cref="Blocks"/> only its edits on those blocks: Edit level. A person
/// may also reject (withdraw) their own (C20.4), also through the shared route (no slug). A person's suggestion follows the document's live projection first, so
/// its current blocks are the ones resolved. A resolved suggestion is 409 <c>suggestion-resolved</c>; blocks that
/// don't hold it are 422 <c>invalid-patch</c>.
/// <para><see cref="FromTool"/> (the tool layer, C26): a machine-authored suggestion holding a pending edit
/// the guardrails flagged (C8's reasons, <c>LargeDeletion</c> and <c>CumulativeDeletion</c> included) isn't accepted,
/// 403 <c>needs-person</c>: a person accepts it in the app. Rejecting it is still allowed.</para>
/// </summary>
public sealed record ResolveSuggestionCommand(
    string Sub, string? WorkspaceSlug, Guid SuggestionId, bool Accept, IReadOnlyList<string>? Blocks, bool FromTool = false)
    : IRequest<SuggestionView>;

public sealed class ResolveSuggestionCommandValidator : AbstractValidator<ResolveSuggestionCommand>
{
    public ResolveSuggestionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty().When(x => x.WorkspaceSlug is not null);
        RuleFor(x => x.SuggestionId).NotEmpty();
        RuleFor(x => x.Blocks).Must(b => b is null || (b.Count <= 500 && b.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 100)))
            .WithMessage("blocks holds at most 500 block ids.");
    }
}

public sealed class ResolveSuggestionCommandHandler(
    IDocumentAccessResolver resolver,
    ISuggestionRepository suggestions,
    ICollabClient collab,
    PersonSuggestions people,
    SuggestionResolver resolverOfSuggestions,
    SuggestionViewBuilder views) : IRequestHandler<ResolveSuggestionCommand, SuggestionView>
{
    public async Task<SuggestionView> Handle(ResolveSuggestionCommand request, CancellationToken cancellationToken)
    {
        var (caller, suggestion) = await SuggestionAccess.RequireAsync(
            resolver, suggestions, request.Sub, request.WorkspaceSlug, request.SuggestionId, orAuthor: !request.Accept, cancellationToken);
        if (request.Accept && request.FromTool && SuggestionNeedsPersonException.Applies(suggestion) is { Count: > 0 } reasons)
            throw new SuggestionNeedsPersonException(reasons);

        Domain.Documents.Projection? before = null;
        if (suggestion.IsPending && suggestion.AuthorKind == SuggestionAuthorKind.Person)
        {
            try
            {
                before = await collab.GetProjectionAsync(caller.Document.Id, cancellationToken);
            }
            catch (CollabRequestException refusal)
            {
                throw refusal.ToProblem();
            }
            await people.FollowAsync(caller.Document, [suggestion], before, notify: false, cancellationToken);
        }
        await resolverOfSuggestions.ResolveAsync(caller.User, caller.Document, suggestion, request.Accept, request.Blocks, cancellationToken, before,
            byPerson: !request.FromTool);
        return await views.ViewAsync(suggestion, cancellationToken);
    }
}

/// <summary>
/// Takes back what the caller accepted or rejected in <see cref="Blocks"/> a moment ago, so the suggestion waits again
/// (CONTRACTS C11): whoever may reject it. 409 <c>undo-expired</c> once the text changed or a few minutes have passed.
/// </summary>
public sealed record UndoSuggestionCommand(string Sub, string WorkspaceSlug, Guid SuggestionId, IReadOnlyList<string>? Blocks)
    : IRequest<SuggestionView>;

public sealed class UndoSuggestionCommandValidator : AbstractValidator<UndoSuggestionCommand>
{
    public UndoSuggestionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SuggestionId).NotEmpty();
        RuleFor(x => x.Blocks).NotEmpty().Must(b => b is null || (b.Count <= 500 && b.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 100)))
            .WithMessage("blocks holds at most 500 block ids.");
    }
}

public sealed class UndoSuggestionCommandHandler(
    IDocumentAccessResolver resolver, ISuggestionRepository suggestions, SuggestionResolver resolverOfSuggestions, SuggestionViewBuilder views)
    : IRequestHandler<UndoSuggestionCommand, SuggestionView>
{
    public async Task<SuggestionView> Handle(UndoSuggestionCommand request, CancellationToken cancellationToken)
    {
        var (caller, suggestion) = await SuggestionAccess.RequireAsync(
            resolver, suggestions, request.Sub, request.WorkspaceSlug, request.SuggestionId, orAuthor: true, cancellationToken);
        await resolverOfSuggestions.UndoAsync(caller.User, caller.Document, suggestion, request.Blocks!, cancellationToken);
        return await views.ViewAsync(suggestion, cancellationToken);
    }
}

/// <summary>Why the caller rejected a suggestion, in one word: the section's next runs are told (CONTRACTS C9). Edit level.</summary>
public sealed record ExplainRejectCommand(string Sub, string WorkspaceSlug, Guid SuggestionId, RejectReason Reason) : IRequest<SuggestionView>;

public sealed class ExplainRejectCommandValidator : AbstractValidator<ExplainRejectCommand>
{
    public ExplainRejectCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SuggestionId).NotEmpty();
        RuleFor(x => x.Reason).IsInEnum();
    }
}

public sealed class ExplainRejectCommandHandler(IDocumentAccessResolver resolver, ISuggestionRepository suggestions, SuggestionViewBuilder views)
    : IRequestHandler<ExplainRejectCommand, SuggestionView>
{
    public async Task<SuggestionView> Handle(ExplainRejectCommand request, CancellationToken cancellationToken)
    {
        var (_, suggestion) = await SuggestionAccess.RequireAsync(
            resolver, suggestions, request.Sub, request.WorkspaceSlug, request.SuggestionId, orAuthor: false, cancellationToken);
        suggestion.Explain(request.Reason);
        await suggestions.SaveChangesAsync(cancellationToken);
        return await views.ViewAsync(suggestion, cancellationToken);
    }
}

/// <summary>
/// Accepts every pending suggestion of a section, oldest first (Members and above): "Accept all". Returns the
/// suggestions as resolved; one whose text was gone is Orphaned.
/// </summary>
public sealed record AcceptAllSuggestionsCommand(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest<IReadOnlyList<SuggestionView>>;

public sealed class AcceptAllSuggestionsCommandValidator : AbstractValidator<AcceptAllSuggestionsCommand>
{
    public AcceptAllSuggestionsCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class AcceptAllSuggestionsCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    SuggestionResolver resolver,
    SuggestionViewBuilder views) : IRequestHandler<AcceptAllSuggestionsCommand, IReadOnlyList<SuggestionView>>
{
    public async Task<IReadOnlyList<SuggestionView>> Handle(AcceptAllSuggestionsCommand request, CancellationToken cancellationToken)
    {
        var (caller, section, document) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, Domain.Workspaces.WorkspacePermission.EditContent,
            cancellationToken);
        LiveSectionAccess.RequireEditable(document);

        var pending = await suggestions.ListPendingBySectionAsync(section.Id, cancellationToken);
        foreach (var suggestion in pending)
        {
            try
            {
                await resolver.ResolveAsync(caller.User, document, suggestion, accept: true, blocks: null, cancellationToken);
            }
            catch (SuggestionResolvedException)
            {
                // Its text was gone: it is Orphaned, and the others are still accepted.
            }
        }
        return await views.ViewsAsync(pending, cancellationToken);
    }
}

internal static class SuggestionAccess
{
    /// <summary>
    /// The suggestion, and the caller at Edit level on its document; with <paramref name="orAuthor"/> also the person who
    /// made it at Comment level (C20.4). A suggestion of a document they can't read is not found.
    /// </summary>
    public static async Task<(DocumentCaller Caller, Suggestion Suggestion)> RequireAsync(
        IDocumentAccessResolver resolver, ISuggestionRepository suggestions, string sub, string? slug, Guid suggestionId, bool orAuthor,
        CancellationToken cancellationToken)
    {
        var suggestion = await suggestions.GetByIdAsync(suggestionId, cancellationToken) ?? throw new RuleException(404, "Suggestion not found.");
        DocumentCaller caller;
        try
        {
            caller = await CollaborationAccess.RequireAsync(
                resolver, sub, slug, suggestion.DocumentId, DocumentAccessLevel.View, cancellationToken);
        }
        catch (RuleException refused) when (refused.Status == 404)
        {
            throw new RuleException(404, "Suggestion not found.");
        }
        var author = suggestion.AuthorKind == SuggestionAuthorKind.Person && suggestion.AuthorUserId == caller.User.Id;
        CollaborationAccess.Require(caller, orAuthor && author ? DocumentAccessLevel.Comment : DocumentAccessLevel.Edit);
        return (caller, suggestion);
    }
}
