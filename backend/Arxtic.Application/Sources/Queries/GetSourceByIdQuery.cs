using Arxtic.Application.Authorization;
using Arxtic.Application.Documents;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR;

namespace Arxtic.Application.Sources.Queries;

public sealed record GetSourceByIdQuery(Guid ProjectId, Guid SourceId, string RequesterSub) : IRequest<SourceDetail>;

/// <param name="Preview">How the text last read from it starts; null while nothing was read.</param>
/// <param name="ReadBy">The sections that read it, in documents outside the trash that the reader has access to.</param>
public sealed record SourceDetail(Source Source, string? Preview, IReadOnlyList<SourceReaderView> ReadBy);

public sealed class GetSourceByIdQueryHandler(
    ISourceRepository sources,
    ISourceSnapshotRepository snapshots,
    ILiveSectionRepository sections,
    IDocumentRepository documents,
    IUserRepository users,
    DocumentShareGrants shares,
    IAccessControlService access) : IRequestHandler<GetSourceByIdQuery, SourceDetail>
{
    private const int PreviewLength = 400;

    public async Task<SourceDetail> Handle(GetSourceByIdQuery request, CancellationToken cancellationToken)
    {
        var (user, membership) = await ProjectAccess.RequireMembershipAsync(
            users, access, request.RequesterSub, request.ProjectId, WorkspacePermission.Read, cancellationToken);
        var source = await ProjectAccess.SourceOfAsync(sources, request.ProjectId, request.SourceId, cancellationToken);
        var hidden = await shares.HiddenFromAsync(membership.Workspace.Id, user.Id, membership.Role, cancellationToken);
        var read = await snapshots.GetLatestSucceededAsync(source.Id, cancellationToken);
        return new SourceDetail(
            source, read?.Text is { Length: > 0 } text ? TextCut.Prefix(text, PreviewLength) : null, await ReadByAsync(source, hidden, cancellationToken));
    }

    private async Task<IReadOnlyList<SourceReaderView>> ReadByAsync(
        Source source, IReadOnlyCollection<Guid> hidden, CancellationToken cancellationToken)
    {
        var readers = (await sections.ListReadingSourceAsync(source.Id, cancellationToken))
            .Where(s => s.Status != LiveSectionStatus.Detached && !hidden.Contains(s.DocumentId)).ToList();
        var inUse = (await documents.GetByIdsAsync(readers.Select(s => s.DocumentId).Distinct().ToList(), cancellationToken))
            .Where(d => !d.IsTrashed).ToDictionary(d => d.Id);
        return readers.Where(s => inUse.ContainsKey(s.DocumentId))
            .Select(s => new SourceReaderView(DocumentPlace.Of(inUse[s.DocumentId]), SectionPlace.Of(s)))
            .OrderBy(r => r.Document.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
