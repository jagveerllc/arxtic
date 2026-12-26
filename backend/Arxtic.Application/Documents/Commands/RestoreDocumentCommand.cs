using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Commands;

/// <summary>Takes a document out of the trash. Restoring one that isn't there returns it unchanged.</summary>
public sealed record RestoreDocumentCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<DocumentView>;

public sealed class RestoreDocumentCommandValidator : AbstractValidator<RestoreDocumentCommand>
{
    public RestoreDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class RestoreDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    ICollabClient collab,
    CollabRetries retries,
    LiveValues values,
    TimeProvider time,
    DocumentViewBuilder views,
    ILogger<RestoreDocumentCommandHandler> logger) : IRequestHandler<RestoreDocumentCommand, DocumentView>
{
    public async Task<DocumentView> Handle(RestoreDocumentCommand request, CancellationToken cancellationToken)
    {
        var (caller, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);

        if (document.Purging)
            throw new Common.ConflictException("Permanent deletion has already started.");
        if (document.IsTrashed)
        {
            document.RestoreFromTrash(time.GetUtcNow().UtcDateTime);
            await documents.SaveChangesAsync(cancellationToken);
            // Readers who opened it in the trash reconnect, now able to edit.
            await collab.TryDisconnectAsync(document.Id, time.GetUtcNow(), retries, logger, cancellationToken);
            await values.CatchUpAsync(document.Id, cancellationToken);
            logger.LogInformation("Restored document {DocumentId} from the trash", document.Id);
        }

        return await views.ViewAsync(document, DocumentAccess.EditorLevel(document), cancellationToken);
    }
}
