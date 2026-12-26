using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Versions;

/// <summary>
/// Restores a version: the collab service writes its content as a new change, so history stays linear, and records
/// a Restore version, which is returned. Any role that may edit content; 409 in the trash; a version of another
/// document is not found.
/// </summary>
public sealed record RestoreVersionCommand(string Sub, string WorkspaceSlug, Guid DocumentId, Guid VersionId) : IRequest<VersionView>;

public sealed class RestoreVersionCommandValidator : AbstractValidator<RestoreVersionCommand>
{
    public RestoreVersionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.VersionId).NotEmpty();
    }
}

public sealed class RestoreVersionCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    IDocumentVersionRepository versions,
    ICollabClient collab,
    VersionViewBuilder views) : IRequestHandler<RestoreVersionCommand, VersionView>
{
    public async Task<VersionView> Handle(RestoreVersionCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);
        if (document.IsTrashed)
            throw new ConflictException("Restore the document from the trash before restoring a version.");
        if (await versions.GetAsync(document.Id, request.VersionId, cancellationToken) is null)
            throw new RuleException(404, "Version not found.");

        CollabRestoreResult restored;
        try
        {
            restored = await collab.RestoreAsync(document.Id, request.VersionId, caller.User.Id, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        document.MarkEdited(caller.User.Id);
        await documents.SaveChangesAsync(cancellationToken);
        return await RecordedVersions.ViewAsync(
            versions, views, document.Id, restored.Version, DocumentVersionReason.Restore, null, caller.User, cancellationToken);
    }
}
