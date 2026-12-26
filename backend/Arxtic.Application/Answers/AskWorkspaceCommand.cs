using Arxtic.Application.Assistant;
using Arxtic.Application.Authorization;
using Arxtic.Domain.Assistant;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Answers;

/// <summary>
/// Asks the workspace a question (CONTRACTS C49.4): answered from the documents its members can open, as one of the
/// assistant's requests (mode <c>workspace</c>, no document) followed through <c>/assistant/runs/{id}</c>; the answer is
/// the run's ID (202).
/// <list type="bullet">
/// <item><b>Who.</b> Owners, Admins and Members of the workspace: Viewers can't use metered features (403), guests and
/// anyone else get 404. <see cref="ProjectId"/> limits it to one project of the workspace (404 otherwise).</item>
/// <item><b>Gates.</b> AI off, <c>Assistant:Enabled=false</c> or <c>Answers:Enabled=false</c>: 404 <c>feature-disabled</c>. A plan without
/// <c>ai</c>: 402 <c>feature-not-included</c>. The workspace's daily cap: 402 <c>limit-reached</c>.</item>
/// <item><b>Limits.</b> The assistant's: <c>Assistant:RequestsPerHour</c> per person, one running request per person,
/// this process's queue (429 <c>rate-limited</c> with <c>Retry-After</c>).</item>
/// <item><b>Input.</b> A question of at most 4,000 characters; <see cref="PreviousRunId"/> one of the person's own
/// questions to this workspace, for a follow-up; <see cref="Model"/> empty (the server's default) or one of the models
/// it offers (C51), else 400.</item>
/// </list>
/// </summary>
public sealed record AskWorkspaceCommand(
    string Sub, string WorkspaceSlug, string Question, Guid? ProjectId, Guid? PreviousRunId, string? Model = null) : IRequest<Guid>;

public sealed class AskWorkspaceCommandValidator : AbstractValidator<AskWorkspaceCommand>
{
    public AskWorkspaceCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Question).Must(q => !string.IsNullOrWhiteSpace(q)).WithMessage("Ask a question.")
            .MaximumLength(AssistantRun.MaxPromptLength).WithMessage($"A question is at most {AssistantRun.MaxPromptLength} characters.");
        RuleFor(x => x.ProjectId).NotEqual(Guid.Empty).When(x => x.ProjectId is not null);
        RuleFor(x => x.PreviousRunId).NotEqual(Guid.Empty).When(x => x.PreviousRunId is not null);
    }
}

public sealed class AskWorkspaceCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IProjectRepository projects,
    IAssistantRunRepository runs,
    AssistantAdmission admission,
    AiModels models,
    IOptions<AssistantOptions> assistant,
    IOptions<AnswersOptions> answers,
    TimeProvider time,
    ILogger<AskWorkspaceCommandHandler> logger) : IRequestHandler<AskWorkspaceCommand, Guid>
{
    public async Task<Guid> Handle(AskWorkspaceCommand request, CancellationToken cancellationToken)
    {
        if (!models.Enabled || !assistant.Value.Enabled || !answers.Value.Enabled)
            throw new FeatureDisabledException("answers");

        var member = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        if (!member.Role.Allows(WorkspacePermission.EditContent))
            throw new RuleException(403, "Ask your workspace uses AI, which Viewers can't use. An Owner or Admin can make you a Member.");
        var (user, workspace) = (member.User, member.Workspace);

        if (request.ProjectId is { } projectId)
        {
            var project = await projects.GetByIdAsync(projectId, cancellationToken);
            if (project is null || project.WorkspaceId != workspace.Id)
                throw new RuleException(404, "Project not found.");
        }

        await admission.AdmitAsync(workspace.Id, user.Id, user.Sub, "Ask your workspace", cancellationToken);

        if (request.PreviousRunId is { } previousId)
        {
            var previous = await runs.ReadAsync(previousId, cancellationToken);
            if (previous is null || previous.UserId != user.Id || previous.WorkspaceId != workspace.Id || previous.Mode != AssistantMode.Workspace)
                throw new RuleException(404, "The earlier question wasn't found.");
        }

        var run = new AssistantRun(Guid.NewGuid(), workspace.Id, user.Id, null, request.ProjectId, AssistantMode.Workspace, request.Question.Trim(),
            request.PreviousRunId, time.GetUtcNow().UtcDateTime);
        run.RecordModel(models.Choose(request.Model).Id);
        await admission.EnqueueAsync(run, new AssistantStart(run.Id, user.Id, [], []), cancellationToken);
        logger.LogInformation("Ask your workspace {RunId} by user {UserId} in workspace {WorkspaceId}{Project}", run.Id, user.Id, workspace.Id,
            request.ProjectId is { } scoped ? $", project {scoped}" : "");
        return run.Id;
    }
}

/// <summary>A question the person asked their workspace, for the Ask page's list (C49.4).</summary>
public sealed record RecentQuestionView(Guid RunId, string Question, Guid? ProjectId, Guid? PreviousRunId, AssistantRunStatus Status, DateTime CreatedAt);

/// <summary>
/// The person's own latest questions to the workspace (at most <see cref="Limit"/>, newest first): members of any role,
/// since Viewers may have asked before their role changed; nobody else's are ever listed.
/// </summary>
public sealed record ListRecentQuestionsQuery(string Sub, string WorkspaceSlug) : IRequest<IReadOnlyList<RecentQuestionView>>
{
    public const int Limit = 20;
}

public sealed class ListRecentQuestionsQueryHandler(IUserRepository users, IAccessControlService access, IAssistantRunRepository runs)
    : IRequestHandler<ListRecentQuestionsQuery, IReadOnlyList<RecentQuestionView>>
{
    public async Task<IReadOnlyList<RecentQuestionView>> Handle(ListRecentQuestionsQuery request, CancellationToken cancellationToken)
    {
        var member = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var recent = await runs.ListRecentAsync(member.User.Id, member.Workspace.Id, AssistantMode.Workspace, ListRecentQuestionsQuery.Limit,
            cancellationToken);
        return recent.Select(r => new RecentQuestionView(r.Id, r.Prompt, r.ProjectId, r.PreviousRunId, r.Status, r.CreatedAt)).ToList();
    }
}
