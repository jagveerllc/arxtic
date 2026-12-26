using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.LiveSections.Queries;

/// <summary>
/// The health page (CONTRACTS C12): what keeps the workspace's documents from staying current, for people who can edit.
/// Documents in the trash and archived projects are left out.
/// </summary>
public sealed record GetHealthQuery(string Sub, string WorkspaceSlug) : IRequest<HealthView>
{
    /// <summary>The most that each list holds.</summary>
    public const int Limit = 100;
}

/// <summary>
/// <see cref="Sources"/> can't be read. <see cref="Sections"/> fail, are stale, were never filled or have nothing to be
/// checked against. <see cref="Documents"/> are overdue for review, or have live sections and nobody who reviews them.
/// </summary>
public sealed record HealthView(
    IReadOnlyList<UnreadableSourceView> Sources, IReadOnlyList<SectionProblemView> Sections, IReadOnlyList<DocumentSummaryView> Documents);

/// <summary>A source that can't be read: why, when it last could, and the sections that read it.</summary>
public sealed record UnreadableSourceView(
    Guid Id, string Name, ConnectorType Type, Guid ProjectId, string? Reason, DateTime? LastReadAt, IReadOnlyList<SourceReaderView> ReadBy);

/// <summary>A section that needs someone, with its state and why (<see cref="SectionStates"/>).</summary>
public sealed record SectionProblemView(DocumentPlace Document, SectionPlace Section, LiveSectionState State, string? Reason);

public sealed class GetHealthQueryValidator : AbstractValidator<GetHealthQuery>
{
    public GetHealthQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
    }
}

public sealed class GetHealthQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    IDocumentRepository documents,
    ISourceRepository sources,
    ILiveSectionRepository sections,
    SectionStates states,
    DocumentShareGrants shares,
    DocumentViewBuilder views) : IRequestHandler<GetHealthQuery, HealthView>
{
    public async Task<HealthView> Handle(GetHealthQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var inUse = (await projects.ListByWorkspaceAsync(caller.Workspace.Id, cancellationToken))
            .Where(p => p.ArchivedAt is null).Select(p => p.Id).ToHashSet();
        if (inUse.Count == 0)
            return new HealthView([], [], []);

        var hidden = await shares.HiddenFromAsync(caller, cancellationToken, toEdit: true);
        var inDocuments = (await documents.ListAsync(new DocumentListQuery(caller.Workspace.Id, null, null, Trashed: false, hidden), cancellationToken))
            .Where(d => inUse.Contains(d.ProjectId)).ToDictionary(d => d.Id);
        var active = (await sections.ListActiveAsync(caller.Workspace.Id, cancellationToken))
            .Where(s => inDocuments.ContainsKey(s.DocumentId)).ToList();
        var known = (await sources.ListByProjectsAsync(inUse, cancellationToken)).ToDictionary(s => s.Id);

        return new HealthView(
            Unreadable(known.Values, active, inDocuments),
            await ProblemsAsync(active, known, inDocuments, cancellationToken),
            await UnreviewedAsync(inDocuments.Values, active, cancellationToken));
    }

    /// <summary>Those that the most sections read first.</summary>
    private static List<UnreadableSourceView> Unreadable(
        IEnumerable<Source> known, IReadOnlyList<LiveSection> active, IReadOnlyDictionary<Guid, Document> inDocuments)
    {
        var readers = active.SelectMany(s => s.SourceIds().Select(id => (Source: id, Section: s)))
            .ToLookup(r => r.Source, r => new SourceReaderView(DocumentPlace.Of(inDocuments[r.Section.DocumentId]), SectionPlace.Of(r.Section)));
        return known.Where(s => s.IsUnreadable)
            .Select(s => new UnreadableSourceView(s.Id, s.Name, s.ConnectorType, s.ProjectId, s.LastError, s.LastReadAtUtc, readers[s.Id].ToList()))
            .OrderByDescending(s => s.ReadBy.Count).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Take(GetHealthQuery.Limit).ToList();
    }

    private async Task<IReadOnlyList<SectionProblemView>> ProblemsAsync(
        IReadOnlyList<LiveSection> active, IReadOnlyDictionary<Guid, Source> known, IReadOnlyDictionary<Guid, Document> inDocuments,
        CancellationToken cancellationToken)
    {
        // Only sections that no update ever went into can still hold just their placeholder, which their document says.
        // A section whose source can't be read is listed with that source.
        var candidates = active.Where(s => !s.SourceIds().Any(id => known.TryGetValue(id, out var source) && source.IsUnreadable))
            .Where(s => s.LastChangedAt is null || s.State is LiveSectionState.Failing or LiveSectionState.Stale
                        || !s.UpstreamSectionIds().Any() && !s.SourceIds().Any() || s.SourceIds().Any(id => !known.ContainsKey(id)))
            .ToList();
        var shown = await states.OfAsync(candidates, known, cancellationToken);
        return candidates
            .Select(s => new SectionProblemView(DocumentPlace.Of(inDocuments[s.DocumentId]), SectionPlace.Of(s), shown[s.Id].State, shown[s.Id].Reason))
            .Where(p => p.State is LiveSectionState.Failing or LiveSectionState.Stale or LiveSectionState.NotFilled or LiveSectionState.CannotCheck)
            .OrderBy(p => p.Document.Title, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Document.Id)
            .Take(GetHealthQuery.Limit).ToList();
    }

    /// <summary>The overdue first, the longest due before the others; then those nobody reviews.</summary>
    private async Task<IReadOnlyList<DocumentSummaryView>> UnreviewedAsync(
        IReadOnlyCollection<Document> inUse, IReadOnlyList<LiveSection> active, CancellationToken cancellationToken)
    {
        var withSections = active.Select(s => s.DocumentId).ToHashSet();
        return (await views.SummariesAsync(inUse.ToList(), cancellationToken))
            .Where(d => d.Review is { State: ReviewState.Overdue } || d.Review?.Owner is null && withSections.Contains(d.Id))
            .OrderBy(d => d.Review?.State == ReviewState.Overdue ? d.Review.DueAt : DateTime.MaxValue)
            .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
            .Take(GetHealthQuery.Limit).ToList();
    }
}
