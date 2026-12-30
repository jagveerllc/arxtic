using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Changes a document's title, brief or project; null leaves a field as it is, and an empty brief clears it. The
/// project must be in the same workspace. A document in the trash can't be changed (409). With the title or brief that
/// the person started from, one that somebody else changed since is 409 <c>document-changed</c>, not overwritten.
/// </summary>
public sealed record UpdateDocumentCommand(
    string Sub,
    string WorkspaceSlug,
    Guid DocumentId,
    string? Title,
    string? Brief,
    Guid? ProjectId,
    string? PreviousTitle = null,
    string? PreviousBrief = null) : IRequest<DocumentView>;

/// <summary>409 <c>document-changed</c>, with the <c>current</c> title or brief.</summary>
public sealed class DocumentChangedException : ProblemException
{
    public DocumentChangedException(string message, string? current)
        : base("document-changed", 409, "Document changed", message) =>
        Extensions = new Dictionary<string, object?> { ["current"] = current };
}

public sealed class UpdateDocumentCommandValidator : AbstractValidator<UpdateDocumentCommand>
{
    public UpdateDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Title!).NotEmpty().WithMessage("Title can't be empty")
            .Must(t => t.Trim().Length <= Document.MaxTitleLength)
            .WithMessage($"Title must be {Document.MaxTitleLength} characters or less")
            .When(x => x.Title is not null);
        RuleFor(x => x.Brief!).Must(b => b.Trim().Length <= Document.MaxBriefLength)
            .WithMessage($"Brief must be {Document.MaxBriefLength} characters or less")
            .When(x => x.Brief is not null);
        RuleFor(x => x.ProjectId).NotEqual(Guid.Empty).When(x => x.ProjectId is not null);
    }
}

public sealed class UpdateDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IProjectRepository projects,
    IDocumentRepository documents,
    DocumentViewBuilder views) : IRequestHandler<UpdateDocumentCommand, DocumentView>
{
    public async Task<DocumentView> Handle(UpdateDocumentCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);

        if (document.IsTrashed)
            throw new ConflictException("Restore the document from the trash before changing it.");

        if (request.ProjectId is { } projectId && projectId != document.ProjectId)
        {
            var project = await projects.GetByIdAsync(projectId, cancellationToken);
            if (project is null || project.WorkspaceId != caller.Workspace.Id)
                throw new RuleException(404, "Project not found.");
        }

        await documents.UpdateHeaderAsync(document, () =>
        {
            if (document.IsTrashed)
                throw new ConflictException("Restore the document from the trash before changing it.");
            if (request.PreviousTitle is { } title && title != document.Title)
                throw new DocumentChangedException("Somebody else renamed the document meanwhile.", document.Title);
            if (request.PreviousBrief is { } brief && brief != (document.Brief ?? ""))
                throw new DocumentChangedException("Somebody else changed the brief meanwhile.", document.Brief);

            if (request.ProjectId is { } project && project != document.ProjectId)
                document.MoveTo(project);
            if (request.Title is not null)
                document.Rename(request.Title);
            if (request.Brief is not null)
                document.SetBrief(request.Brief);
        }, cancellationToken);
        return await views.ViewAsync(document, caller.Level, cancellationToken);
    }
}
