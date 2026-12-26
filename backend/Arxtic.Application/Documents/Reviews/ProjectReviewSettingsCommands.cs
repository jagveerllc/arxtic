using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Reviews;

/// <summary>
/// A project's review settings (CONTRACTS C12.2 <c>GET …/projects/{projectId}/review-settings</c>): the default interval
/// of its documents that have none of their own, and whether they are checked every week (C12.3). For every member.
/// </summary>
public sealed record GetProjectReviewSettingsQuery(string Sub, Guid ProjectId) : IRequest<ProjectReviewSettingsView>;

public sealed class GetProjectReviewSettingsQueryValidator : AbstractValidator<GetProjectReviewSettingsQuery>
{
    public GetProjectReviewSettingsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty();
    }
}

public sealed class GetProjectReviewSettingsQueryHandler(IUserRepository users, IAccessControlService access, IDocumentReviewRepository reviews)
    : IRequestHandler<GetProjectReviewSettingsQuery, ProjectReviewSettingsView>
{
    public async Task<ProjectReviewSettingsView> Handle(GetProjectReviewSettingsQuery request, CancellationToken cancellationToken)
    {
        var (_, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.Sub, request.ProjectId, WorkspacePermission.Read, cancellationToken);
        var settings = await reviews.GetProjectSettingsAsync(membership.Project.Id, cancellationToken);
        return new ProjectReviewSettingsView(
            membership.Project.Id, settings?.IntervalDays, DocumentReview.DefaultIntervalDays, settings?.WeeklyChecks ?? false);
    }
}

/// <summary>
/// Sets a project's default review interval (null for the built-in one) and weekly checks (CONTRACTS C12.2 <c>PUT
/// …/projects/{projectId}/review-settings {intervalDays, weeklyChecks}</c>). Owners and Admins only. The interval applies
/// at once to the project's documents without one of their own: their due dates move with it.
/// </summary>
public sealed record UpdateProjectReviewSettingsCommand(string Sub, Guid ProjectId, int? IntervalDays, bool WeeklyChecks)
    : IRequest<ProjectReviewSettingsView>;

public sealed class UpdateProjectReviewSettingsCommandValidator : AbstractValidator<UpdateProjectReviewSettingsCommand>
{
    public UpdateProjectReviewSettingsCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty();
        RuleFor(x => x.IntervalDays!.Value)
            .InclusiveBetween(DocumentReview.MinIntervalDays, DocumentReview.MaxIntervalDays)
            .WithName("intervalDays")
            .WithMessage($"A review interval is {DocumentReview.MinIntervalDays} to {DocumentReview.MaxIntervalDays} days")
            .When(x => x.IntervalDays is not null);
    }
}

public sealed class UpdateProjectReviewSettingsCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentReviewRepository reviews,
    TimeProvider time) : IRequestHandler<UpdateProjectReviewSettingsCommand, ProjectReviewSettingsView>
{
    public async Task<ProjectReviewSettingsView> Handle(UpdateProjectReviewSettingsCommand request, CancellationToken cancellationToken)
    {
        var (_, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.Sub, request.ProjectId, WorkspacePermission.ManageSettings, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var settings = await reviews.GetProjectSettingsAsync(membership.Project.Id, cancellationToken);
        if (settings is null)
        {
            settings = new ProjectReviewSettings(membership.Project.Id, membership.Workspace.Id, now);
            await reviews.AddProjectSettingsAsync(settings, cancellationToken);
        }
        settings.Set(request.IntervalDays, request.WeeklyChecks, now);
        await reviews.SaveChangesAsync(cancellationToken);
        return new ProjectReviewSettingsView(membership.Project.Id, settings.IntervalDays, DocumentReview.DefaultIntervalDays, settings.WeeklyChecks);
    }
}
