using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Versions;

/// <summary>
/// Records the document's current state as a named version, through the collab service (any role that may edit
/// content; 409 in the trash).
/// </summary>
public sealed record NameVersionCommand(string Sub, string WorkspaceSlug, Guid DocumentId, string Name) : IRequest<VersionView>;

public sealed class NameVersionCommandValidator : AbstractValidator<NameVersionCommand>
{
    public const int MaxNameLength = 200;

    public NameVersionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().WithMessage("A version name is required")
            .Must(n => n.Trim().Length <= MaxNameLength).WithMessage($"A version name must be {MaxNameLength} characters or less");
    }
}

public sealed class NameVersionCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentVersionRepository versions,
    ICollabClient collab,
    VersionViewBuilder views) : IRequestHandler<NameVersionCommand, VersionView>
{
    public async Task<VersionView> Handle(NameVersionCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);
        if (document.IsTrashed)
            throw new ConflictException("Restore the document from the trash before naming a version.");

        var name = request.Name.Trim();
        CollabVersionRef created;
        try
        {
            created = await collab.NameVersionAsync(document.Id, name, caller.User.Id, cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }

        return await RecordedVersions.ViewAsync(versions, views, document.Id, created, DocumentVersionReason.Named, name, caller.User, cancellationToken);
    }
}

/// <summary>Reads back a version the collab service just recorded.</summary>
internal static class RecordedVersions
{
    /// <summary>
    /// The version's row, which the collab service writes before it answers. Should it not be readable yet, the view
    /// is built from what the request knows.
    /// </summary>
    public static async Task<VersionView> ViewAsync(
        IDocumentVersionRepository versions, VersionViewBuilder views, Guid documentId, CollabVersionRef created,
        DocumentVersionReason reason, string? name, User by, CancellationToken cancellationToken)
    {
        var row = await versions.GetAsync(documentId, created.Id, cancellationToken);
        return row is not null
            ? await views.ViewAsync(row, cancellationToken)
            : new VersionView(created.Id, created.Number, reason, name, null, DateTime.UtcNow, [UserRef.From(by)], null);
    }
}
