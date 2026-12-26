using Arxtic.Application.Common;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Arxtic.Application.Documents.Personal;

/// <summary>A document the caller starred, and when (CONTRACTS C12.1).</summary>
public sealed record DocumentStarView(Guid DocumentId, DateTime StarredAt);

/// <summary>
/// Stars a document for the caller (CONTRACTS C12.1): any member who can read it, Viewers included, since a star is
/// theirs alone. Starring it again changes nothing and answers the first star. A document in the trash can't be starred
/// (409), and a person stars at most <see cref="DocumentStar.MaxPerWorkspace"/> documents in a workspace (409).
/// </summary>
public sealed record StarDocumentCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<DocumentStarView>;

public sealed class StarDocumentCommandValidator : AbstractValidator<StarDocumentCommand>
{
    public StarDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class StarDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IPersonalDocumentRepository personal,
    TimeProvider time) : IRequestHandler<StarDocumentCommand, DocumentStarView>
{
    public async Task<DocumentStarView> Handle(StarDocumentCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);

        if (await personal.StarredAtAsync(caller.User.Id, document.Id, cancellationToken) is { } starred)
            return new DocumentStarView(document.Id, starred);
        if (document.IsTrashed)
            throw new ConflictException("Restore the document from the trash before starring it.");
        if (await personal.CountStarsAsync(caller.User.Id, document.WorkspaceId, cancellationToken) >= DocumentStar.MaxPerWorkspace)
            throw new ConflictException($"You can star up to {DocumentStar.MaxPerWorkspace} documents in a workspace. Unstar some first.");

        var now = time.GetUtcNow().UtcDateTime;
        await personal.StarAsync(new DocumentStar(caller.User.Id, document.Id, document.WorkspaceId, now), cancellationToken);
        // Another tab may have starred it first: answer the star that is stored.
        return new DocumentStarView(document.Id, await personal.StarredAtAsync(caller.User.Id, document.Id, cancellationToken) ?? now);
    }
}

/// <summary>Removes the caller's star from a document (CONTRACTS C12.1). Idempotent; a trashed document too.</summary>
public sealed record UnstarDocumentCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class UnstarDocumentCommandValidator : AbstractValidator<UnstarDocumentCommand>
{
    public UnstarDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class UnstarDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IPersonalDocumentRepository personal) : IRequestHandler<UnstarDocumentCommand>
{
    public async Task Handle(UnstarDocumentCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        await personal.UnstarAsync(caller.User.Id, document.Id, cancellationToken);
    }
}

/// <summary>
/// Records that the caller opened a document in the editor (CONTRACTS C12.1), for their recent documents: any member
/// who can read it. A document in the trash isn't recorded; nothing is returned either way.
/// </summary>
public sealed record RecordDocumentVisitCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class RecordDocumentVisitCommandValidator : AbstractValidator<RecordDocumentVisitCommand>
{
    public RecordDocumentVisitCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class RecordDocumentVisitCommandHandler(
    IDocumentAccessResolver documentAccess,
    IPersonalDocumentRepository personal,
    TimeProvider time) : IRequestHandler<RecordDocumentVisitCommand>
{
    public async Task Handle(RecordDocumentVisitCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        if (!document.IsTrashed)
            await personal.RecordVisitAsync(
                new DocumentVisit(caller.User.Id, document.Id, document.WorkspaceId, time.GetUtcNow().UtcDateTime), cancellationToken);
    }
}
