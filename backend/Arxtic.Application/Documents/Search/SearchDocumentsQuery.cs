using Arxtic.Application.Authorization;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// A search result (CONTRACTS C12 <c>SearchHit</c>). <see cref="SnippetHtml"/> contains only <c>&lt;mark&gt;</c> tags;
/// <see cref="UpdatedAt"/> is when the document was last edited (<c>COALESCE(last_edited_at, updated_at)</c>).
/// </summary>
public sealed record SearchHitView(Guid DocumentId, Guid ProjectId, string Title, string SnippetHtml, DateTime UpdatedAt);

/// <summary>The hits, and the words that were searched for instead when those asked for found nothing (C12 <c>SearchResults</c>).</summary>
public sealed record SearchResultsView(IReadOnlyList<SearchHitView> Hits, string? Corrected);

/// <summary>
/// Full-text search of the workspace's documents (any member), narrowed by <see cref="SearchFilters"/>. Documents in the
/// trash are left out. Title matches rank above text matches; the last word also matches as a prefix. With
/// <paramref name="Related"/> it is the documents that say something like it in other words (<see cref="RelatedDocuments"/>),
/// which takes longer: a page shows what has the words first.
/// </summary>
public sealed record SearchDocumentsQuery(string Sub, string WorkspaceSlug, string Query, SearchFilters Filters, bool Related = false)
    : IRequest<SearchResultsView>;

public sealed class SearchDocumentsQueryValidator : AbstractValidator<SearchDocumentsQuery>
{
    public const int MaxQueryLength = 200;

    public SearchDocumentsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Query).NotEmpty().WithMessage("A search query is required")
            .MaximumLength(MaxQueryLength).WithMessage($"A search query must be {MaxQueryLength} characters or less");
        RuleFor(x => x.Filters.ProjectId).NotEqual(Guid.Empty).When(x => x.Filters.ProjectId is not null);
    }
}

public sealed class SearchDocumentsQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    DocumentFinder finder) : IRequestHandler<SearchDocumentsQuery, SearchResultsView>
{
    public const int MaxResults = 50;

    public async Task<SearchResultsView> Handle(SearchDocumentsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var scope = await finder.ScopeAsync(caller, request.Filters, cancellationToken);
        var found = request.Related
            ? new FoundDocuments(await finder.FindRelatedAsync(scope, request.Query, cancellationToken), null)
            : await finder.FindAsync(scope, request.Query, MaxResults, cancellationToken);
        return new SearchResultsView(
            found.Matches.Select(m => new SearchHitView(m.DocumentId, m.ProjectId, m.Title, SearchSnippet.ToHtml(m.Headline), m.UpdatedAt)).ToList(),
            found.Corrected);
    }
}
