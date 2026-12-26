using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts;
using MediatR;

namespace Arxtic.Application.Workspaces.Activity;

/// <summary>
/// What an entry is about (C50.3 <c>ActivityTarget</c>). A document or project that still exists in the workspace is
/// named as it is now and <see cref="Exists"/>; otherwise <see cref="Label"/> is its name when the entry was recorded.
/// </summary>
public sealed record ActivityTargetView(string Kind, Guid Id, string Label, bool Exists);

/// <summary>
/// One entry of the activity log (C50.3 <c>ActivityEntry</c>). <see cref="Actor"/> and <see cref="Person"/> are named
/// as they are now; null means a former member whose account was erased (or, for <see cref="Person"/>, nobody).
/// </summary>
public sealed record ActivityEntryView(
    long Id,
    DateTime At,
    string Action,
    string Category,
    UserRef? Actor,
    UserRef? Person,
    ActivityTargetView? Target,
    string? Subject,
    string? From,
    string? To);

/// <summary>
/// <c>GET /api/workspaces/{slug}/activity?category=&amp;cursor=&amp;limit=</c> (C50.3): the workspace's activity log,
/// newest first, for its Owners and Admins (403 for other members). <see cref="Category"/> narrows it to one of
/// <see cref="WorkspaceActions.Categories"/>.
/// </summary>
public sealed record GetWorkspaceActivityQuery(string Sub, string WorkspaceSlug, string? Category, string? Cursor, int? Limit)
    : IRequest<ListPage<ActivityEntryView>>;

public sealed class GetWorkspaceActivityQueryValidator : AbstractValidator<GetWorkspaceActivityQuery>
{
    public GetWorkspaceActivityQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Category)
            .Must(category => category is null || WorkspaceActions.Categories.ContainsKey(category))
            .WithMessage($"category is one of {string.Join(", ", WorkspaceActions.Categories.Keys)}.");
    }
}

public sealed class GetWorkspaceActivityQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IWorkspaceActivityRepository activity,
    IDocumentRepository documents,
    IProjectRepository projects) : IRequestHandler<GetWorkspaceActivityQuery, ListPage<ActivityEntryView>>
{
    public async Task<ListPage<ActivityEntryView>> Handle(GetWorkspaceActivityQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.ManageMembers, cancellationToken);
        var workspaceId = caller.Workspace.Id;
        var actions = request.Category is { } category ? WorkspaceActions.Categories[category] : null;
        var page = await activity.ListAsync(workspaceId, actions, request.Cursor, request.Limit, cancellationToken);

        var people = (await users.GetByIdsAsync(
                page.Items.SelectMany(a => new[] { a.ActorUserId, a.PersonUserId }).OfType<Guid>().Distinct().ToList(), cancellationToken))
            .ToDictionary(u => u.Id);
        var documentIds = TargetIds(page.Items, ActivityTargetKinds.Document);
        var liveDocuments = documentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : (await documents.GetByIdsAsync(documentIds, cancellationToken))
                .Where(d => d.WorkspaceId == workspaceId).ToDictionary(d => d.Id, d => d.Title);
        var liveProjects = TargetIds(page.Items, ActivityTargetKinds.Project).Count == 0
            ? new Dictionary<Guid, string>()
            : (await projects.ListByWorkspaceAsync(workspaceId, cancellationToken)).ToDictionary(p => p.Id, p => p.Name);

        UserRef? Person(Guid? id) =>
            id is not { } userId ? null : people.TryGetValue(userId, out var user) ? UserRef.From(user) : UserRef.Unknown(userId);

        ActivityTargetView? Target(WorkspaceActivity entry)
        {
            if (entry.TargetKind is not { } kind || entry.TargetId is not { } id)
                return null;
            var live = kind switch
            {
                ActivityTargetKinds.Document => liveDocuments,
                ActivityTargetKinds.Project => liveProjects,
                _ => null
            };
            return live is not null && live.TryGetValue(id, out var name)
                ? new ActivityTargetView(kind, id, name, true)
                : new ActivityTargetView(kind, id, entry.TargetLabel ?? string.Empty, false);
        }

        return page.Select(a => new ActivityEntryView(
                a.Id,
                DateTime.SpecifyKind(a.OccurredAt, DateTimeKind.Utc),
                a.Action,
                WorkspaceActions.CategoryOf(a.Action) ?? "other",
                Person(a.ActorUserId),
                Person(a.PersonUserId),
                Target(a),
                a.Subject,
                a.From,
                a.To));
    }

    private static List<Guid> TargetIds(IEnumerable<WorkspaceActivity> page, string kind) =>
        page.Where(a => a.TargetKind == kind).Select(a => a.TargetId).OfType<Guid>().Distinct().ToList();
}
