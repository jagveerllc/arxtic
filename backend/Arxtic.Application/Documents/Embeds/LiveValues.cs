using Arxtic.Application.Documents.Collab;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Embeds;

/// <summary>
/// Writes what sections say now into the documents that show them as live values (CONTRACTS C42.8). The sections'
/// changes were approved where they are, so nobody is asked again.
/// </summary>
public sealed class LiveValues(ISectionEmbedRepository embeds, ICollabClient collab, CollabRetries retries, ILogger<LiveValues> logger)
{
    /// <summary>So many documents may fail before the collab service counts as down.</summary>
    public const int MostFailures = 3;

    /// <summary>
    /// Brings the values in and from these documents up to date. A document the collab service fails at is tried again in the
    /// background, and doesn't hold up the others.
    /// </summary>
    /// <exception cref="CollabUnavailableException">The collab service can't be reached or is down: try again later.</exception>
    public async Task RefreshAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        var outdated = await embeds.ListOutdatedValuesAsync(documentIds, cancellationToken);
        var failures = 0;
        foreach (var host in outdated.GroupBy(v => v.DocumentId))
        {
            var values = host.ToDictionary(v => v.SectionId, v => v.Text);
            try
            {
                var changed = await collab.SetValuesAsync(host.Key, values, cancellationToken);
                logger.LogInformation("Updated {Count} live values in document {DocumentId}", changed, host.Key);
            }
            catch (CollabRequestException refusal)
            {
                logger.LogWarning(refusal, "Couldn't update the live values in document {DocumentId}", host.Key);
            }
            catch (CollabUnavailableException ex) when (ex.FailedAtThis && ++failures < MostFailures)
            {
                logger.LogWarning(ex, "Couldn't update the live values in document {DocumentId}. It is tried again", host.Key);
                retries.Retry($"values:{host.Key}", $"the live values in document {host.Key}", (client, ct) => client.SetValuesAsync(host.Key, values, ct));
            }
        }
    }

    /// <summary>
    /// The same after a document came back from the trash or was opened up: what changed meanwhile was passed over. Without
    /// the collab service its values wait for the next change in one of the documents.
    /// </summary>
    public async Task CatchUpAsync(Guid documentId, CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync([documentId], cancellationToken);
        }
        catch (CollabUnavailableException ex)
        {
            logger.LogWarning(ex, "Couldn't bring the live values in and from document {DocumentId} up to date", documentId);
        }
    }
}

/// <summary>
/// A live value in a document (C42.8): whether it is <paramref name="Kept"/> current there, and where it comes from, or no
/// source when that is gone, or isn't for the person or this document to see.
/// </summary>
public sealed record LiveValueView(Guid SectionId, bool Kept, LiveValueSourceView? Source);

/// <summary>The section that keeps the value, and what it says now (null while that isn't one short text).</summary>
public sealed record LiveValueSourceView(Guid DocumentId, string DocumentTitle, string Title, string? Value, DateTime? LastChangedAt);

/// <summary>A live value of a document the caller, a member, can open.</summary>
public sealed record GetLiveValueQuery(string Sub, string WorkspaceSlug, Guid DocumentId, Guid SectionId) : IRequest<LiveValueView>;

public sealed class GetLiveValueQueryValidator : AbstractValidator<GetLiveValueQuery>
{
    public GetLiveValueQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class GetLiveValueQueryHandler(
    IDocumentAccessResolver access, ILiveSectionRepository sections, IDocumentRepository documents, ISectionEmbedRepository embeds)
    : IRequestHandler<GetLiveValueQuery, LiveValueView>
{
    public async Task<LiveValueView> Handle(GetLiveValueQuery request, CancellationToken cancellationToken)
    {
        var host = await DocumentAccess.RequireAsync(
            access, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        var source = await LiveValueSource.FindAsync(host, request.SectionId, access, sections, documents, cancellationToken);
        var kept = await embeds.ListKeptValuesAsync(host.Document.Id, cancellationToken);
        return new LiveValueView(request.SectionId, kept.Contains(request.SectionId), source);
    }
}

/// <summary>
/// Keeps a section's value current in a document from now on. The caller can edit the document and open the section's; a
/// section of a restricted document stays in that document.
/// </summary>
public sealed record KeepLiveValueCommand(string Sub, string WorkspaceSlug, Guid DocumentId, Guid SectionId) : IRequest<LiveValueView>;

public sealed class KeepLiveValueCommandValidator : AbstractValidator<KeepLiveValueCommand>
{
    public KeepLiveValueCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class KeepLiveValueCommandHandler(
    IDocumentAccessResolver access, ILiveSectionRepository sections, IDocumentRepository documents, ISectionEmbedRepository embeds,
    LiveValues values) : IRequestHandler<KeepLiveValueCommand, LiveValueView>
{
    public async Task<LiveValueView> Handle(KeepLiveValueCommand request, CancellationToken cancellationToken)
    {
        var host = await DocumentAccess.RequireAsync(
            access, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        var source = await LiveValueSource.FindAsync(host, request.SectionId, access, sections, documents, cancellationToken)
                     ?? throw new RuleException(404, "Live section not found.");
        await embeds.KeepValuesAsync(host.Document.Id, [request.SectionId], cancellationToken);
        await values.RefreshAsync([host.Document.Id], cancellationToken);
        return new LiveValueView(request.SectionId, true, source);
    }
}

internal static class LiveValueSource
{
    /// <summary>The section, when it is attached to a document the caller can open and that this one may show (C16.9).</summary>
    public static async Task<LiveValueSourceView?> FindAsync(
        DocumentCaller host, Guid sectionId, IDocumentAccessResolver access, ILiveSectionRepository sections, IDocumentRepository documents,
        CancellationToken cancellationToken)
    {
        var section = await sections.GetByIdAsync(sectionId, cancellationToken);
        if (section is null || section.Status == LiveSectionStatus.Detached || section.WorkspaceId != host.Workspace.Id)
            return null;
        var own = section.DocumentId == host.Document.Id;
        var document = own ? host.Document : (await access.ResolveAsync(host.User.Sub, section.DocumentId, cancellationToken))?.Document;
        if (document is null || document.IsTrashed || document.Restricted && !own)
            return null;
        var stored = await documents.GetProjectionAsync(document.Id, cancellationToken);
        return new LiveValueSourceView(document.Id, document.Title, section.Title, stored?.Section(sectionId)?.Value, section.LastChangedAt);
    }
}
