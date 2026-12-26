using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.LiveSections.Templates;

/// <summary>
/// Saves a document as a template of its workspace (CONTRACTS C14.1, Members and above): its accepted text and the
/// live sections in it, with the sources they read as inputs (<see cref="WorkspaceTemplates"/>). A document in the
/// trash can't be saved (409), nor one more than a workspace keeps (409), nor one too long (413). The answer is the
/// gallery's view of the new template, with <c>leftOut</c>.
/// </summary>
public sealed record SaveDocumentAsTemplateCommand(
    string Sub, string WorkspaceSlug, Guid DocumentId, string Name, string? Description) : IRequest<TemplateSummaryView>;

public sealed class SaveDocumentAsTemplateCommandValidator : AbstractValidator<SaveDocumentAsTemplateCommand>
{
    public SaveDocumentAsTemplateCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        WorkspaceTemplateRules.Describe(this, x => x.Name, x => x.Description);
    }
}

public sealed class SaveDocumentAsTemplateCommandHandler(
    IDocumentAccessResolver documentAccess, WorkspaceTemplates templates, TemplateViews views)
    : IRequestHandler<SaveDocumentAsTemplateCommand, TemplateSummaryView>
{
    public async Task<TemplateSummaryView> Handle(SaveDocumentAsTemplateCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        if (document.IsTrashed)
            throw new ConflictException("Restore the document from the trash before saving it as a template.");

        var member = new WorkspaceCaller(caller.User, caller.Workspace, caller.Role!.Value);
        var (template, leftOut) = await templates.SaveAsync(member, document, request.Name, request.Description, cancellationToken);
        var summary = new WorkspaceTemplateSummary(
            template.Id, template.Name, template.Description, template.Sections, template.CreatedByUserId, template.CreatedAt, template.UpdatedAt);
        var view = (await views.WorkspaceAsync(member, [summary], cancellationToken))[0];
        return view with { LeftOut = leftOut };
    }
}

/// <summary>
/// Renames a workspace template or changes its description (C14.1): its maker, or an Owner or Admin. Another
/// workspace's template, or one that's gone, is not found; one the caller may see but not change is 403.
/// </summary>
public sealed record UpdateWorkspaceTemplateCommand(
    string Sub, string WorkspaceSlug, Guid TemplateId, string Name, string? Description) : IRequest<TemplateSummaryView>;

public sealed class UpdateWorkspaceTemplateCommandValidator : AbstractValidator<UpdateWorkspaceTemplateCommand>
{
    public UpdateWorkspaceTemplateCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.TemplateId).NotEmpty();
        WorkspaceTemplateRules.Describe(this, x => x.Name, x => x.Description);
    }
}

public sealed class UpdateWorkspaceTemplateCommandHandler(
    IUserRepository users, IAccessControlService access, IWorkspaceTemplateRepository templates, TemplateViews views, TimeProvider time)
    : IRequestHandler<UpdateWorkspaceTemplateCommand, TemplateSummaryView>
{
    public async Task<TemplateSummaryView> Handle(UpdateWorkspaceTemplateCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var template = await WorkspaceTemplateRules.RequireManageableAsync(templates, caller, request.TemplateId, cancellationToken);
        template.Describe(request.Name, request.Description, time.GetUtcNow().UtcDateTime);
        await templates.SaveChangesAsync(cancellationToken);
        var summary = new WorkspaceTemplateSummary(
            template.Id, template.Name, template.Description, template.Sections, template.CreatedByUserId, template.CreatedAt, template.UpdatedAt);
        return (await views.WorkspaceAsync(caller, [summary], cancellationToken))[0];
    }
}

/// <summary>
/// Deletes a workspace template (C14.1): its maker, or an Owner or Admin. Documents made from it keep everything they
/// got from it; images it copied stay as files of the workspace.
/// </summary>
public sealed record DeleteWorkspaceTemplateCommand(string Sub, string WorkspaceSlug, Guid TemplateId) : IRequest;

public sealed class DeleteWorkspaceTemplateCommandValidator : AbstractValidator<DeleteWorkspaceTemplateCommand>
{
    public DeleteWorkspaceTemplateCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.TemplateId).NotEmpty();
    }
}

public sealed class DeleteWorkspaceTemplateCommandHandler(
    IUserRepository users, IAccessControlService access, IWorkspaceTemplateRepository templates)
    : IRequestHandler<DeleteWorkspaceTemplateCommand>
{
    public async Task Handle(DeleteWorkspaceTemplateCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var template = await WorkspaceTemplateRules.RequireManageableAsync(templates, caller, request.TemplateId, cancellationToken);
        await templates.DeleteAsync(template, cancellationToken);
    }
}

internal static class WorkspaceTemplateRules
{
    public static void Describe<T>(
        AbstractValidator<T> validator, System.Linq.Expressions.Expression<Func<T, string>> name,
        System.Linq.Expressions.Expression<Func<T, string?>> description)
    {
        validator.RuleFor(name).Must(n => n is not null && n.Trim().Length > 0).WithMessage("Name can't be empty")
            .Must(n => n is null || OneLineLength(n) <= WorkspaceTemplate.MaxNameLength)
            .WithMessage($"Name must be {WorkspaceTemplate.MaxNameLength} characters or less");
        validator.RuleFor(description).Must(d => d is null || d.Trim().Length <= WorkspaceTemplate.MaxDescriptionLength)
            .WithMessage($"Description must be {WorkspaceTemplate.MaxDescriptionLength} characters or less");
    }

    /// <summary>The workspace's template, when the caller may change it (else 403); another workspace's is not found.</summary>
    public static async Task<WorkspaceTemplate> RequireManageableAsync(
        IWorkspaceTemplateRepository templates, WorkspaceCaller caller, Guid templateId, CancellationToken cancellationToken)
    {
        var template = await templates.GetAsync(caller.Workspace.Id, templateId, cancellationToken)
            ?? throw new RuleException(404, "Template not found.");
        if (!TemplateViews.CanManage(caller, template.CreatedByUserId))
            throw new RuleException(403, "Only the template's maker, or an Owner or Admin, can change it.");
        return template;
    }

    private static int OneLineLength(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Length;
}
