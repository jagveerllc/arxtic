using Arxtic.Application.Authorization;
using Arxtic.Application.LiveSections;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Embeds;

/// <summary>
/// An embedded section through the workspace routes (C42.6 <c>GET documents/{docId}/embeds/{sectionId}</c>): any member
/// with View on the host, which must list the embed (C42.5 step 2: 404 otherwise, as for a host they can't see). With
/// a matching <see cref="IfNoneMatch"/>, only the ETag (304).
/// </summary>
public sealed record GetSectionEmbedQuery(string Sub, string WorkspaceSlug, Guid DocumentId, Guid SectionId, string? IfNoneMatch)
    : IRequest<SectionEmbedResult>;

public sealed class GetSectionEmbedQueryValidator : AbstractValidator<GetSectionEmbedQuery>
{
    public GetSectionEmbedQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class GetSectionEmbedQueryHandler(
    IDocumentAccessResolver access,
    IDocumentRepository documents,
    SectionEmbedResolver resolver,
    IOptions<EmbedsOptions> options) : IRequestHandler<GetSectionEmbedQuery, SectionEmbedResult>
{
    public async Task<SectionEmbedResult> Handle(GetSectionEmbedQuery request, CancellationToken cancellationToken)
    {
        var host = await DocumentAccess.RequireAsync(
            access, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.Read, cancellationToken);
        return await SectionEmbedAnswer.ForAsync(host, request.SectionId, request.IfNoneMatch, documents, resolver, options.Value, cancellationToken);
    }
}

/// <summary>
/// An embedded section through the shared routes (C42.6 <c>GET /api/shared/documents/{docId}/embeds/{sectionId}</c>), for
/// anyone with View on the host, guests included: a guest gets only C42.5's guest answers (content, or not-available).
/// </summary>
public sealed record GetSharedSectionEmbedQuery(string Sub, Guid DocumentId, Guid SectionId, string? IfNoneMatch) : IRequest<SectionEmbedResult>;

public sealed class GetSharedSectionEmbedQueryValidator : AbstractValidator<GetSharedSectionEmbedQuery>
{
    public GetSharedSectionEmbedQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class GetSharedSectionEmbedQueryHandler(
    IDocumentAccessResolver access,
    IDocumentRepository documents,
    SectionEmbedResolver resolver,
    IOptions<EmbedsOptions> options) : IRequestHandler<GetSharedSectionEmbedQuery, SectionEmbedResult>
{
    public async Task<SectionEmbedResult> Handle(GetSharedSectionEmbedQuery request, CancellationToken cancellationToken)
    {
        var host = await DocumentAccess.RequireAsync(access, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        return await SectionEmbedAnswer.ForAsync(host, request.SectionId, request.IfNoneMatch, documents, resolver, options.Value, cancellationToken);
    }
}

internal static class SectionEmbedAnswer
{
    public static async Task<SectionEmbedResult> ForAsync(
        DocumentCaller host, Guid sectionId, string? ifNoneMatch, IDocumentRepository documents, SectionEmbedResolver resolver,
        EmbedsOptions options, CancellationToken cancellationToken)
    {
        await SectionEmbedViews.RequireEmbeddedAsync(documents, host.Document.Id, sectionId, cancellationToken);
        var resolution = await resolver.ResolveAsync(host, sectionId, cancellationToken);
        var (etag, view) = SectionEmbedViews.Build(resolution, options.PollSeconds);
        return SectionEmbedViews.Matches(ifNoneMatch, etag) ? new SectionEmbedResult(etag, null) : new SectionEmbedResult(etag, view);
    }
}

/// <summary>
/// The sections a member may embed (C42.6 <c>GET sections?q=&amp;exclude=</c>): attached live sections of the workspace's
/// documents outside the trash, matched by their title or their document's, most recently changed first, at most
/// <see cref="ListEmbeddableSectionsQueryHandler.Max"/>; <see cref="Exclude"/>'s own sections left out (a document never
/// embeds itself). Each says how many documents show it now. With <see cref="ValuesFor"/>, the live values that document
/// may show (C42.8), its own included, each with what it says.
/// </summary>
public sealed record ListEmbeddableSectionsQuery(string Sub, string WorkspaceSlug, string? Q, Guid? Exclude, Guid? ValuesFor)
    : IRequest<IReadOnlyList<EmbeddableSectionView>>;

public sealed class ListEmbeddableSectionsQueryValidator : AbstractValidator<ListEmbeddableSectionsQuery>
{
    public ListEmbeddableSectionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.Q).MaximumLength(200);
    }
}

public sealed class ListEmbeddableSectionsQueryHandler(
    IUserRepository users,
    IAccessControlService accessControl,
    DocumentShareGrants shares,
    ISectionEmbedRepository embeds) : IRequestHandler<ListEmbeddableSectionsQuery, IReadOnlyList<EmbeddableSectionView>>
{
    public const int Max = 50;

    public async Task<IReadOnlyList<EmbeddableSectionView>> Handle(ListEmbeddableSectionsQuery request, CancellationToken cancellationToken)
    {
        var caller = await WorkspaceAccess.RequireAsync(users, accessControl, request.Sub, request.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        var hidden = await shares.HiddenFromAsync(caller, cancellationToken);
        IReadOnlyCollection<Guid> excluded = request.Exclude is { } own ? [.. hidden, own] : hidden;
        var rows = await embeds.SearchSectionsAsync(caller.Workspace.Id, request.Q, excluded, request.ValuesFor, Max, cancellationToken);
        var hosts = await embeds.ListHostsAsync(caller.Workspace.Id, rows.Select(r => r.SectionId).ToList(), cancellationToken);
        return rows.Select(r => new EmbeddableSectionView(
                r.SectionId, r.Title, r.DocumentId, r.DocumentTitle, r.Mode, r.LastChangedAt, hosts.GetValueOrDefault(r.SectionId)?.Count ?? 0, r.Value))
            .ToList();
    }
}

/// <summary>
/// The documents that show a section (C42.6 <c>GET sections/{sectionId}/embedded-in</c>), for its delete confirmation:
/// any member, for a section of the workspace (another's is not found). The hosts are the documents the caller can open
/// outside the trash whose stored projection embeds it or shows it as a live value.
/// </summary>
public sealed record ListEmbeddedInQuery(string Sub, string WorkspaceSlug, Guid SectionId) : IRequest<EmbeddedInView>;

public sealed class ListEmbeddedInQueryValidator : AbstractValidator<ListEmbeddedInQuery>
{
    public ListEmbeddedInQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
    }
}

public sealed class ListEmbeddedInQueryHandler(
    IDocumentAccessResolver access,
    ILiveSectionRepository sections,
    IDocumentRepository documents,
    DocumentShareGrants shares,
    ISectionEmbedRepository embeds) : IRequestHandler<ListEmbeddedInQuery, EmbeddedInView>
{
    public async Task<EmbeddedInView> Handle(ListEmbeddedInQuery request, CancellationToken cancellationToken)
    {
        var (caller, section, _) = await LiveSectionAccess.RequireAsync(
            access, sections, request.Sub, request.WorkspaceSlug, request.SectionId, WorkspacePermission.Read, cancellationToken);
        var hosts = (await embeds.ListHostsAsync(caller.Workspace.Id, [section.Id], cancellationToken)).GetValueOrDefault(section.Id) ?? [];
        var hidden = hosts.Count == 0 ? [] : await shares.HiddenFromAsync(caller.Workspace.Id, caller.User.Id, caller.Role!.Value, cancellationToken);
        var found = hosts.Count == 0 ? [] : await documents.GetByIdsAsync(hosts.Except(hidden).ToList(), cancellationToken);
        return new EmbeddedInView(found
            .Where(d => d.WorkspaceId == caller.Workspace.Id && !d.IsTrashed && d.Id != section.DocumentId)
            .OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id)
            .Select(d => new EmbeddedInDocumentView(d.Id, d.Title))
            .ToList());
    }
}
