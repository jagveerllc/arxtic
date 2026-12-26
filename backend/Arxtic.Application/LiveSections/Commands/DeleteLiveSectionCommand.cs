using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Commands;

/// <summary>
/// Deletes a live section (Members and above): the collab service unwraps its node, keeping the content, and the
/// section, its inputs, items, runs and jobs go. Its suggestions stay in the document, still resolvable, with no
/// section. A detached section's node is already gone, so only the rows are deleted.
/// </summary>
public sealed record DeleteLiveSectionCommand(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest;

public sealed class DeleteLiveSectionCommandValidator : AbstractValidator<DeleteLiveSectionCommand>
{
    public DeleteLiveSectionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class DeleteLiveSectionCommandHandler(
    IDocumentAccessResolver documentAccess,
    ILiveSectionRepository sections,
    ICollabClient collab,
    DocumentLiveSections cleanup,
    ILogger<DeleteLiveSectionCommandHandler> logger) : IRequestHandler<DeleteLiveSectionCommand>
{
    public async Task Handle(DeleteLiveSectionCommand request, CancellationToken cancellationToken)
    {
        var (_, section, document) = await LiveSectionAccess.RequireAsync(
            documentAccess, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.EditContent, cancellationToken);
        LiveSectionAccess.RequireEditable(document);

        if (section.Status != LiveSectionStatus.Detached)
        {
            try
            {
                await collab.RemoveLiveSectionAsync(document.Id, section.Id, cancellationToken);
            }
            catch (CollabRequestException ex) when (ex.Kind == CollabErrorKind.NotFound)
            {
                // The node is already gone (the placement sweep hasn't noticed yet, or it never arrived).
                logger.LogInformation("Live section {SectionId} wasn't in document {DocumentId}; deleting it anyway", section.Id, document.Id);
            }
            catch (CollabRequestException ex)
            {
                throw ex.ToProblem();
            }
        }

        await cleanup.DeleteJobsAndRunsAsync([section.Id], cancellationToken);
        try
        {
            // A run or a check may have written the section while its node was removed: delete it as stored now.
            await SectionWrites.SaveLatestAsync(sections, section.Id, latest => sections.DeleteAsync(latest, cancellationToken), logger,
                cancellationToken);
        }
        catch (RuleException refused) when (refused.Status == 404)
        {
            // Deleted meanwhile (another request, or the sweep for abandoned sections): gone either way.
        }
        logger.LogInformation("Deleted live section {SectionId} of document {DocumentId}", section.Id, document.Id);
    }
}
