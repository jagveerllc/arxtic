using Arxtic.Application.Authorization;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Projects;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents;

/// <summary>
/// Creates a document in a project the caller may edit: the row first, then the collab service creates the content
/// and version 1. If that fails the row is removed again; the request answers 502 <c>collab-unavailable</c>, or 422
/// <c>invalid-content</c> / 409 <c>document-conflict</c> when the collab service refused it. Not finding the row it
/// was just given is the server's own inconsistency, so that stays a 502 the client may retry.
/// </summary>
public sealed class DocumentCreator(
    IProjectRepository projects,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    FileStore store,
    ICollabClient collab,
    ILogger<DocumentCreator> logger)
{
    /// <exception cref="RuleException">404. The project isn't in the caller's workspace.</exception>
    public async Task<Project> RequireProjectAsync(WorkspaceCaller caller, Guid projectId, CancellationToken cancellationToken)
    {
        var project = await projects.GetByIdAsync(projectId, cancellationToken);
        return project is null || project.WorkspaceId != caller.Workspace.Id
            ? throw new RuleException(404, "Project not found.")
            : project;
    }

    public Task<Document> CreateAsync(
        WorkspaceCaller caller, Project project, string title, CollabContent? content, CollabCreateReason reason,
        CancellationToken cancellationToken) =>
        CreateAsync(caller, project, title, content, reason, templateKey: null, cancellationToken);

    /// <param name="templateKey">The built-in template the document is made from, if any.</param>
    public Task<Document> CreateAsync(
        WorkspaceCaller caller, Project project, string title, CollabContent? content, CollabCreateReason reason, string? templateKey,
        CancellationToken cancellationToken) =>
        CreateAsync(caller, project, title, (_, _) => Task.FromResult(content), reason, templateKey, cancellationToken);

    /// <param name="prepare">
    /// Runs once the row exists, before the collab service creates the content, and gives that content: a DOCX import
    /// stores its images as files of the new document here (CONTRACTS C24.1). If it or the create fails, the row goes,
    /// its file rows with it, and their stored objects are deleted.
    /// </param>
    /// <param name="templateKey">The built-in template the document is made from, if any.</param>
    public Task<Document> CreateAsync(
        WorkspaceCaller caller, Project project, string title, Func<Document, CancellationToken, Task<CollabContent?>> prepare,
        CollabCreateReason reason, string? templateKey, CancellationToken cancellationToken) =>
        CreateAsync(caller, project, title, prepare, reason, templateKey, documentId: null, cancellationToken);

    /// <param name="documentId">The new document's id when it must be known first (an archive import links to it).</param>
    public async Task<Document> CreateAsync(
        WorkspaceCaller caller, Project project, string title, Func<Document, CancellationToken, Task<CollabContent?>> prepare,
        CollabCreateReason reason, string? templateKey, Guid? documentId, CancellationToken cancellationToken)
    {
        var document = new Document(caller.Workspace.Id, project.Id, title, caller.User.Id, templateKey, documentId);
        await documents.AddAsync(document, cancellationToken);
        await documents.SaveChangesAsync(cancellationToken);

        try
        {
            var content = await prepare(document, cancellationToken);
            await collab.CreateDocumentAsync(document.Id, content, reason, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Collab service didn't create document {DocumentId}; removing it: {Message}", document.Id, ex.Message);
            var objects = await files.ListStorageKeysByDocumentAsync(document.Id, CancellationToken.None);
            await documents.DeleteAsync(document, CancellationToken.None);
            await documents.SaveChangesAsync(CancellationToken.None);
            if (objects.Count > 0)
                await store.DeleteObjectsAsync(objects, CancellationToken.None);

            if (ex is CollabRequestException refusal)
                throw refusal.Kind == CollabErrorKind.NotFound
                    ? new CollabUnavailableException("The collab service couldn't find the new document. Try again.")
                    : refusal.ToProblem();
            throw;
        }

        logger.LogInformation("Created document {DocumentId} in project {ProjectId} ({Reason})", document.Id, project.Id, reason);
        return document;
    }
}
