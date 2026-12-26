using Arxtic.Application.Authorization;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Files;

/// <summary>Signed URLs by file id (CONTRACTS C22). Files the caller can't read are left out, never revealed.</summary>
public sealed record SignedFilesView(IReadOnlyDictionary<Guid, string> Urls);

/// <summary>
/// A file through a signed URL (C22 <c>GET /api/files/{fileId}?exp=&amp;sig=</c>), for anyone holding one. A
/// tampered, expired or wrong-purpose signature, and a file that doesn't exist, are all not found. <c>Member</c> says that the
/// URL was made for a member of the workspace, and is signed with the rest.
/// </summary>
public sealed record GetSignedFileQuery(Guid FileId, string? Exp, string? Sig, bool Member) : IRequest<SignedFileDownload>;

/// <summary>The file, and until when its signed URL lasts (it may be cached no longer).</summary>
public sealed record SignedFileDownload(FileDownload File, DateTimeOffset ExpiresAt);

public sealed class GetSignedFileQueryHandler(SignedFileUrls signed, IDocumentFileRepository files, FileDownloads downloads)
    : IRequestHandler<GetSignedFileQuery, SignedFileDownload>
{
    public async Task<SignedFileDownload> Handle(GetSignedFileQuery request, CancellationToken cancellationToken)
    {
        if (!signed.IsValid(request.FileId, request.Exp, request.Sig, request.Member))
            throw new RuleException(404, "File not found.");
        var file = await files.GetByIdAsync(request.FileId, cancellationToken) ?? throw new RuleException(404, "File not found.");
        return new SignedFileDownload(
            await downloads.OpenAsync(file, request.Member, cancellationToken),
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(request.Exp!, System.Globalization.CultureInfo.InvariantCulture)));
    }
}

/// <summary>
/// A document's file through the shared routes (C22 <c>GET /api/shared/documents/{id}/files/{fileId}</c>), at View or
/// above: a file of the document's workspace uploaded for the document or shown in its current content.
/// </summary>
public sealed record GetSharedFileQuery(string Sub, Guid DocumentId, Guid FileId) : IRequest<FileDownload>;

public sealed class GetSharedFileQueryValidator : AbstractValidator<GetSharedFileQuery>
{
    public GetSharedFileQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.FileId).NotEmpty();
    }
}

public sealed class GetSharedFileQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileDownloads downloads) : IRequestHandler<GetSharedFileQuery, FileDownload>
{
    public async Task<FileDownload> Handle(GetSharedFileQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var file = await files.GetByIdAsync(request.FileId, cancellationToken);
        if (file is null || !DocumentFileRules.BelongsTo(DocumentFileInfo.Of(file), caller.Document,
                await documents.GetProjectionAsync(caller.Document.Id, cancellationToken)))
            throw new RuleException(404, "File not found.");
        return await downloads.OpenAsync(file, member: !caller.IsGuest, cancellationToken);
    }
}

/// <summary>
/// Signed URLs for the editor (C22 <c>POST /api/workspaces/{slug}/files/sign</c>), valid <c>Files:SignedUrlMinutes</c>:
/// any member, for files of the workspace and the documents they can open. At most 200 ids.
/// </summary>
public sealed record SignFilesCommand(string Sub, string WorkspaceSlug, IReadOnlyList<Guid> FileIds) : IRequest<SignedFilesView>;

public sealed class SignFilesCommandValidator : AbstractValidator<SignFilesCommand>
{
    public SignFilesCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.FileIds).NotNull().Must(ids => ids.Count is > 0 and <= SignedFileUrls.MaxPerRequest)
            .WithMessage($"fileIds holds 1 to {SignedFileUrls.MaxPerRequest} ids.");
    }
}

public sealed class SignFilesCommandHandler(
    IUserRepository users,
    IAccessControlService access,
    IDocumentFileRepository files,
    DocumentShareGrants shares,
    SignedFileUrls signed) : IRequestHandler<SignFilesCommand, SignedFilesView>
{
    public async Task<SignedFilesView> Handle(SignFilesCommand request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, access, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var found = await files.ListInfoAsync(request.FileIds.ToList(), cancellationToken);
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        return new SignedFilesView(found
            .Where(f => DocumentFileRules.Readable(f, caller.Workspace.Id, hidden))
            .ToDictionary(f => f.Id, f => signed.ForEditor(f.Id, member: true)));
    }
}

/// <summary>
/// Signed URLs through the shared routes (C22 <c>POST /api/shared/documents/{id}/files/sign</c>), at View or above, for
/// the document's files (as <see cref="GetSharedFileQuery"/>).
/// </summary>
public sealed record SignSharedFilesCommand(string Sub, Guid DocumentId, IReadOnlyList<Guid> FileIds) : IRequest<SignedFilesView>;

public sealed class SignSharedFilesCommandValidator : AbstractValidator<SignSharedFilesCommand>
{
    public SignSharedFilesCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.FileIds).NotNull().Must(ids => ids.Count is > 0 and <= SignedFileUrls.MaxPerRequest)
            .WithMessage($"fileIds holds 1 to {SignedFileUrls.MaxPerRequest} ids.");
    }
}

public sealed class SignSharedFilesCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    SignedFileUrls signed) : IRequestHandler<SignSharedFilesCommand, SignedFilesView>
{
    public async Task<SignedFilesView> Handle(SignSharedFilesCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var projection = await documents.GetProjectionAsync(caller.Document.Id, cancellationToken);
        var found = await files.ListInfoAsync(request.FileIds.ToList(), cancellationToken);
        return new SignedFilesView(found.Where(f => DocumentFileRules.BelongsTo(f, caller.Document, projection))
            .ToDictionary(f => f.Id, f => signed.ForEditor(f.Id, member: !caller.IsGuest)));
    }
}
