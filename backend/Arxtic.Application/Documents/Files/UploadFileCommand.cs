using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Storage;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// Uploads a file to the workspace, optionally for one of its documents (any role that may edit content). Refused
/// with 413 <c>file-too-large</c> over <c>Storage:MaxFileBytes</c>, 415 <c>unsupported-file-type</c> unless
/// <see cref="FileTypes"/> recognizes it (its type comes from the bytes, not the client), 404 for a document of
/// another workspace, 409 for one in the trash, and 402 <c>limit-reached</c> past the workspace's <c>storage_mb</c>. The stored name's extension follows the detected type
/// (<see cref="FileNames.WithExtensionFor"/>).
/// </summary>
public sealed record UploadFileCommand(
    string Sub,
    string WorkspaceSlug,
    Guid? DocumentId,
    string? FileName,
    string? ClaimedContentType,
    byte[] Content) : IRequest<FileRefView>;

public sealed class UploadFileCommandValidator : AbstractValidator<UploadFileCommand>
{
    public UploadFileCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEqual(Guid.Empty).When(x => x.DocumentId is not null);
        RuleFor(x => x.Content).NotEmpty().WithMessage("The file is empty.");
    }
}

public sealed class UploadFileCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentAccessResolver documentAccess,
    IDocumentFileRepository files,
    FileStore store,
    WorkspaceStorage storage,
    IOptions<StorageOptions> options,
    ILogger<UploadFileCommandHandler> logger) : IRequestHandler<UploadFileCommand, FileRefView>
{
    public async Task<FileRefView> Handle(UploadFileCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.EditContent, cancellationToken);

        if (request.DocumentId is { } documentId)
        {
            var (_, document) = await DocumentAccess.RequireAsync(
                documentAccess, request.Sub, request.WorkspaceSlug, documentId, WorkspacePermission.EditContent, cancellationToken);
            if (document.IsTrashed)
                throw new ConflictException("Restore the document from the trash before adding files to it.");
        }

        var max = options.Value.MaxFileBytes;
        if (request.Content.LongLength > max)
            throw new FileTooLargeException(max);

        var cleanName = FileNames.Clean(request.FileName, "file");
        var contentType = FileTypes.Detect(request.Content, request.ClaimedContentType, cleanName)
                          ?? throw new UnsupportedFileTypeException(
                              "Only PNG, JPEG, GIF and WebP images, PDF, and UTF-8 text, Markdown and CSV files can be uploaded.",
                              FileTypes.Allowed);
        // The name is what a download is saved as, so its extension must say what the bytes are.
        var name = FileNames.WithExtensionFor(cleanName, contentType);
        await storage.RequireRoomAsync(caller.Workspace, request.Content.LongLength, cancellationToken);

        var file = new DocumentFile(caller.Workspace.Id, request.DocumentId, name, contentType, request.Content.LongLength, caller.User.Id);
        await store.StoreAsync(file, request.Content, cancellationToken);
        try
        {
            await files.AddAsync(file, cancellationToken);
            await files.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // An object without its row would never be served or deleted.
            if (file.StorageKey is { } key)
                await store.DeleteObjectsAsync([key], CancellationToken.None);
            throw;
        }

        logger.LogInformation("Stored file {FileId} ({ContentType}, {Size} bytes) in workspace {WorkspaceId}",
            file.Id, contentType, file.SizeBytes, caller.Workspace.Id);
        return new FileRefView(file.Id, FileRefView.UrlFor(caller.Workspace.Slug, file.Id), file.Name, file.ContentType, file.SizeBytes);
    }
}
