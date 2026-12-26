using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>
/// The review page (CONTRACTS C12): every change that waits in the workspace, for people who can edit. The document whose
/// newest change is the latest comes first, and within a document the oldest change. With a <see cref="Limit"/> of 0 only the
/// count, for the sidebar.
/// </summary>
public sealed record ListWaitingChangesQuery(string Sub, string WorkspaceSlug, int Limit) : IRequest<WaitingChangesView>
{
    public const int MaxLimit = 100;
}

/// <summary><see cref="Total"/> counts all that wait; <see cref="Changes"/> holds the first of them.</summary>
public sealed record WaitingChangesView(int Total, IReadOnlyList<WaitingChangeView> Changes);

/// <summary>
/// A suggestion, where it is, and what it changes. <see cref="Changes"/> is empty for a moment after it was made, until its
/// document is stored.
/// </summary>
public sealed record WaitingChangeView(
    DocumentPlace Document, SectionPlace? Section, SuggestionView Suggestion, IReadOnlyList<SuggestionChange> Changes);

public sealed class ListWaitingChangesQueryValidator : AbstractValidator<ListWaitingChangesQuery>
{
    public ListWaitingChangesQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Limit).InclusiveBetween(0, ListWaitingChangesQuery.MaxLimit);
    }
}

public sealed class ListWaitingChangesQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentRepository documents,
    ILiveSectionRepository sections,
    ISuggestionRepository suggestions,
    DocumentShareGrants shares,
    SuggestionViewBuilder views) : IRequestHandler<ListWaitingChangesQuery, WaitingChangesView>
{
    public async Task<WaitingChangesView> Handle(ListWaitingChangesQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken, toEdit: true);
        var total = await suggestions.CountWaitingAsync(caller.Workspace.Id, hidden, cancellationToken);
        if (total == 0 || request.Limit == 0)
            return new WaitingChangesView(total, []);

        var waiting = await suggestions.ListWaitingAsync(caller.Workspace.Id, hidden, request.Limit, cancellationToken);
        var changes = await suggestions.ListChangesAsync(waiting.Select(s => s.Id).ToList(), cancellationToken);
        var inDocuments = (await documents.ListAsync(
                new DocumentListQuery(caller.Workspace.Id, null, null, Trashed: false, hidden, Ids: waiting.Select(s => s.DocumentId).ToHashSet()),
                cancellationToken))
            .ToDictionary(d => d.Id, d => new DocumentPlace(d.Id, d.Title, d.ProjectId));
        var inSections = (await sections.ListByIdsAsync(waiting.Select(s => s.SectionId).OfType<Guid>().ToHashSet(), cancellationToken))
            .ToDictionary(s => s.Id, s => SectionPlace.Of(s));
        var shown = await views.ViewsAsync(waiting, cancellationToken);
        return new WaitingChangesView(total, shown
            .Where(s => inDocuments.ContainsKey(s.DocumentId))
            .Select(s => new WaitingChangeView(
                inDocuments[s.DocumentId], s.SectionId is { } section ? inSections.GetValueOrDefault(section) : null, s, changes[s.Id].ToList()))
            .ToList());
    }
}
