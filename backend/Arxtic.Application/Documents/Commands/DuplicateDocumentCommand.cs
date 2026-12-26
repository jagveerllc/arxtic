using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Duplication;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Duplicates a document (CONTRACTS C12, Members and above): a copy of its accepted text, with its live sections
/// recreated to ask first, in its own project or another of the workspace (<see cref="DocumentDuplicator"/>). A
/// document in the trash can't be duplicated (409). The copy is titled "Copy of …" unless the request names it.
/// </summary>
public sealed record DuplicateDocumentCommand(
    string Sub,
    string WorkspaceSlug,
    Guid DocumentId,
    Guid? ProjectId,
    string? Title) : IRequest<DocumentView>;

public sealed class DuplicateDocumentCommandValidator : AbstractValidator<DuplicateDocumentCommand>
{
    public DuplicateDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.ProjectId).NotEqual(Guid.Empty).When(x => x.ProjectId is not null).WithMessage("Project id must be a project's id");
        When(x => x.Title is not null, () =>
        {
            RuleFor(x => x.Title!).Must(t => t.Trim().Length > 0).WithMessage("Title can't be empty")
                .Must(t => t.Trim().Length <= Document.MaxTitleLength)
                .WithMessage($"Title must be {Document.MaxTitleLength} characters or less");
        });
    }
}

public sealed class DuplicateDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    DocumentCreator creator,
    DocumentDuplicator duplicator,
    DocumentViewBuilder views) : IRequestHandler<DuplicateDocumentCommand, DocumentView>
{
    public async Task<DocumentView> Handle(DuplicateDocumentCommand request, CancellationToken cancellationToken)
    {
        var (caller, original) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        if (original.IsTrashed)
            throw new ConflictException("Restore the document from the trash before duplicating it.");

        var member = new WorkspaceCaller(caller.User, caller.Workspace, caller.Role!.Value);
        var project = await creator.RequireProjectAsync(member, request.ProjectId ?? original.ProjectId, cancellationToken);
        var title = request.Title?.Trim() is { Length: > 0 } named ? named : DocumentDuplicator.DefaultTitle(original.Title);

        var copy = await duplicator.DuplicateAsync(member, original, project, title, cancellationToken);
        return await views.ViewAsync(copy, DocumentAccess.EditorLevel(copy), cancellationToken);
    }
}
