using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Commands;

/// <summary>
/// Moves a document to the trash, or with <see cref="Permanent"/> deletes it for good with its content, versions,
/// files (objects in an object store too), live sections and suggestions. Only a document already in the trash can be deleted for good (409
/// otherwise), so one request never destroys a document someone may still be using. Moving to the trash twice is a
/// no-op.
/// </summary>
public sealed record DeleteDocumentCommand(string Sub, string WorkspaceSlug, Guid DocumentId, bool Permanent) : IRequest;

public sealed class DeleteDocumentCommandValidator : AbstractValidator<DeleteDocumentCommand>
{
    public DeleteDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class DeleteDocumentCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    ICollabClient collab,
    CollabRetries retries,
    TimeProvider time,
    DocumentPurge purge,
    ILogger<DeleteDocumentCommandHandler> logger) : IRequestHandler<DeleteDocumentCommand>
{
    public async Task Handle(DeleteDocumentCommand request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId,
            WorkspacePermission.EditContent, cancellationToken);

        if (!request.Permanent)
        {
            if (document.IsTrashed)
                return;
            document.MoveToTrash(time.GetUtcNow().UtcDateTime);
            await documents.SaveChangesAsync(cancellationToken);
            // Open editors reconnect, now read-only.
            await collab.TryDisconnectAsync(document.Id, time.GetUtcNow(), retries, logger, cancellationToken);
            logger.LogInformation("Moved document {DocumentId} to the trash", document.Id);
            return;
        }

        if (!document.IsTrashed)
            throw new ConflictException("Move the document to the trash before deleting it permanently.");

        if (!document.Purging)
        {
            // Persist before any cross-context work. A concurrent restore changes the concurrency token.
            document.BeginPurge(time.GetUtcNow().UtcDateTime);
            await documents.SaveChangesAsync(cancellationToken);
        }
        await purge.DeleteAsync(document, cancellationToken);
    }
}
