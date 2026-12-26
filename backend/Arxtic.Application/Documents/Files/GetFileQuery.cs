using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Files;

/// <summary>
/// A file of the workspace, for any member; a file of another workspace, or of a document the caller can't open, is not
/// found.
/// </summary>
public sealed record GetFileQuery(string Sub, string WorkspaceSlug, Guid FileId) : IRequest<FileDownload>;

public sealed class GetFileQueryValidator : AbstractValidator<GetFileQuery>
{
    public GetFileQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class GetFileQueryHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentFileRepository files,
    DocumentShareGrants shares,
    FileDownloads downloads) : IRequestHandler<GetFileQuery, FileDownload>
{
    public async Task<FileDownload> Handle(GetFileQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(
            users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);

        var file = await files.GetByIdAsync(request.FileId, cancellationToken);
        if (file is null || file.WorkspaceId != caller.Workspace.Id
            || file.DocumentId is { } documentId && (await shares.HiddenFromAsync(caller, cancellationToken)).Contains(documentId))
            throw new RuleException(404, "File not found.");

        return await downloads.OpenAsync(file, member: true, cancellationToken);
    }
}
