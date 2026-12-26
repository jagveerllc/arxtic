using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Commands;
using Arxtic.Application.Documents.Docx;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Google;

/// <summary>
/// Creates a document from a Google Doc (CONTRACTS C36.5), for anyone who may edit content: the Doc is exported from
/// Drive as a Word file through the account it was picked with, then imported exactly as an uploaded one is (C24.1: the
/// collab service converts it, its images become files of the new document, and the view carries <c>warnings</c>).
/// The document is titled after the Doc. A file nobody picked for the project: 422 <c>google-file-unavailable</c>.
/// </summary>
/// <param name="File">The ID of a file picked for the project.</param>
public sealed record ImportGoogleDocCommand(string Sub, string WorkspaceSlug, Guid ProjectId, string File) : IRequest<DocumentView>;

public sealed class ImportGoogleDocCommandValidator : AbstractValidator<ImportGoogleDocCommand>
{
    public ImportGoogleDocCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.ProjectId).NotEmpty().WithMessage("Project id is required");
        RuleFor(x => x.File)
            .NotEmpty().WithMessage("Choose a Google Doc.")
            .Must(f => f is null || PickedFiles.IsId(f)).WithMessage("file must be the ID of a file chosen in Google Drive.");
    }
}

public sealed class ImportGoogleDocCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    DocumentCreator creator,
    IGoogleDocExport export,
    ISender sender,
    IOptions<DocumentsOptions> documentsOptions) : IRequestHandler<ImportGoogleDocCommand, DocumentView>
{
    public async Task<DocumentView> Handle(ImportGoogleDocCommand request, CancellationToken cancellationToken)
    {
        // Access first: nothing reaches Google for someone who can't create content here, or for another workspace's project.
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);
        var project = await creator.RequireProjectAsync(caller, request.ProjectId, cancellationToken);

        var doc = await export.ExportDocxAsync(project.Id, request.File, documentsOptions.Value.MaxDocxImportBytes, cancellationToken);
        return await sender.Send(
            new ImportDocumentCommand(request.Sub, request.WorkspaceSlug, project.Id, $"{doc.Name}{DocxFiles.Extension}", DocxFiles.ContentType, doc.Docx),
            cancellationToken);
    }
}
