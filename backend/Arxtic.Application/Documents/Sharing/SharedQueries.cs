using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Queries;
using Arxtic.Application.Documents.Reviews;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Suggestions;
using Arxtic.Application.Sources;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Sharing;

/// <summary>
/// Documents shared with the caller where they aren't a member (CONTRACTS C16.3 <c>GET /api/shared</c>): directly or
/// by link, that they can open now, newest share first, at most <see cref="ListSharedDocumentsQueryHandler.Max"/>.
/// </summary>
public sealed record ListSharedDocumentsQuery(string Sub) : IRequest<IReadOnlyList<SharedDocumentView>>;

public sealed class ListSharedDocumentsQueryValidator : AbstractValidator<ListSharedDocumentsQuery>
{
    public ListSharedDocumentsQueryValidator() => RuleFor(x => x.Sub).NotEmpty();
}

public sealed class ListSharedDocumentsQueryHandler(
    IUserRepository users,
    IDocumentSharingRepository sharing,
    IDocumentRepository documents,
    IWorkspaceRepository workspaces,
    TimeProvider time) : IRequestHandler<ListSharedDocumentsQuery, IReadOnlyList<SharedDocumentView>>
{
    public const int Max = 200;

    public async Task<IReadOnlyList<SharedDocumentView>> Handle(ListSharedDocumentsQuery request, CancellationToken cancellationToken)
    {
        var user = await users.RequireAsync(request.Sub, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;

        var shares = await sharing.ListSharesForUserAsync(user.Id, cancellationToken);
        if (shares.Count == 0)
            return [];
        var links = await sharing.ListLinksAsync(shares.Where(s => s.LinkId is not null).Select(s => s.LinkId!.Value).ToList(), cancellationToken);
        var byDocument = (await documents.GetByIdsAsync(shares.Select(s => s.DocumentId).ToList(), cancellationToken)).ToDictionary(d => d.Id);

        var memberships = (await workspaces.ListForUserAsync(user.Id, cancellationToken)).Select(m => m.Workspace.Id).ToHashSet();
        var openWorkspaces = new Dictionary<Guid, Workspace?>();
        var found = new List<(Document Document, Workspace Workspace, DocumentAccessLevel Level, DocumentShare Share, Guid SharedBy)>();
        foreach (var group in shares.GroupBy(s => s.DocumentId))
        {
            if (!byDocument.TryGetValue(group.Key, out var document) || memberships.Contains(document.WorkspaceId))
                continue;
            if (!openWorkspaces.TryGetValue(document.WorkspaceId, out var workspace))
            {
                workspace = await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken);
                if (workspace is not null && (workspace.IsDeleted || !workspace.PlanAt(time).Included))
                    workspace = null;
                openWorkspaces[document.WorkspaceId] = workspace;
            }
            if (workspace is null)
                continue;

            var granting = group.Where(s => s.Grants(links.FirstOrDefault(l => l.Id == s.LinkId), now) is not null).ToList();
            if (DocumentAccess.Now(null, document.IsTrashed,
                    DocumentAccess.Effective(null, document.Restricted, DocumentAccess.Highest(granting, links, now))) is not { } level)
                continue;
            var newest = granting.MaxBy(s => s.UpdatedAt)!;
            var sharedBy = newest.Source == ShareSource.Link
                ? links.First(l => l.Id == newest.LinkId).CreatedByUserId
                : newest.CreatedByUserId;
            found.Add((document, workspace, level, newest, sharedBy));
        }

        var people = found.Count == 0 ? new Dictionary<Guid, UserRef>()
            : (await users.GetByIdsAsync(found.Select(f => f.SharedBy).Distinct().ToList(), cancellationToken)).ToDictionary(u => u.Id, UserRef.From);
        return found
            .OrderByDescending(f => f.Share.UpdatedAt).ThenBy(f => f.Document.Id)
            .Take(Max)
            .Select(f => new SharedDocumentView(
                f.Document.Id, f.Document.Title, f.Workspace.Name, f.Level,
                people.GetValueOrDefault(f.SharedBy) ?? UserRef.Unknown(f.SharedBy), f.Share.UpdatedAt, f.Document.LastEditedAt))
            .ToList();
    }
}

/// <summary>One document through the shared routes (C16.3 <c>GET /api/shared/documents/{id}</c>), at View or above.</summary>
public sealed record GetSharedDocumentQuery(string Sub, Guid DocumentId) : IRequest<SharedDocumentDetailView>;

public sealed class GetSharedDocumentQueryValidator : AbstractValidator<GetSharedDocumentQuery>
{
    public GetSharedDocumentQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class GetSharedDocumentQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentRepository documents,
    IUserRepository users,
    DocumentReviewViews reviews) : IRequestHandler<GetSharedDocumentQuery, SharedDocumentDetailView>
{
    public async Task<SharedDocumentDetailView> Handle(GetSharedDocumentQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var document = caller.Document;
        var content = await documents.GetContentSummariesAsync([document.Id], cancellationToken);
        var creator = await users.GetByIdAsync(document.CreatedByUserId, cancellationToken);
        return new SharedDocumentDetailView(
            document.Id,
            document.Title,
            document.Brief,
            caller.Workspace.Name,
            caller.Level,
            creator is null ? UserRef.Unknown(document.CreatedByUserId) : UserRef.From(creator),
            document.LastEditedAt,
            content.GetValueOrDefault(document.Id)?.LiveSectionCount ?? 0,
            caller.IsGuest)
        {
            // The badge only: guests can't open the review's settings or history (C12.2).
            Review = (await reviews.ForAsync([document], cancellationToken)).GetValueOrDefault(document.Id),
        };
    }
}

/// <summary>
/// Leaves a shared document (C16.3 <c>DELETE /api/shared/documents/{id}</c>): removes the caller's own Direct, Link and Group
/// shares on it and closes their connections (C16.7). A member keeps their role.
/// </summary>
public sealed record LeaveSharedDocumentCommand(string Sub, Guid DocumentId) : IRequest;

public sealed class LeaveSharedDocumentCommandValidator : AbstractValidator<LeaveSharedDocumentCommand>
{
    public LeaveSharedDocumentCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class LeaveSharedDocumentCommandHandler(
    IUserRepository users,
    IDocumentSharingRepository sharing,
    ShareRevocations revocations,
    TimeProvider time) : IRequestHandler<LeaveSharedDocumentCommand>
{
    public async Task Handle(LeaveSharedDocumentCommand request, CancellationToken cancellationToken)
    {
        var user = await users.RequireAsync(request.Sub, cancellationToken);
        var shares = await sharing.ListSharesAsync(request.DocumentId, user.Id, cancellationToken);
        if (shares.Count == 0)
            throw new RuleException(404, "Document not found.");

        foreach (var share in shares)
            sharing.RemoveShare(share);
        await sharing.SaveChangesAsync(cancellationToken);
        await revocations.DisconnectUserAsync(request.DocumentId, user.Id, time.GetUtcNow());
    }
}

/// <summary>
/// The document's live sections as readers see them (C16.3 <c>GET /api/shared/documents/{id}/sections</c>): title,
/// mode, state and how fresh each is, never instructions, settings or which sources. Detached sections are left out.
/// </summary>
public sealed record ListSharedSectionsQuery(string Sub, Guid DocumentId) : IRequest<IReadOnlyList<LiveSectionBadgeView>>;

public sealed class ListSharedSectionsQueryValidator : AbstractValidator<ListSharedSectionsQuery>
{
    public ListSharedSectionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class ListSharedSectionsQueryHandler(IDocumentAccessResolver documentAccess, ILiveSectionRepository sections, SectionStates states)
    : IRequestHandler<ListSharedSectionsQuery, IReadOnlyList<LiveSectionBadgeView>>
{
    public async Task<IReadOnlyList<LiveSectionBadgeView>> Handle(ListSharedSectionsQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var shown = (await sections.ListByDocumentAsync(caller.Document.Id, cancellationToken))
            .Where(s => s.Status != LiveSectionStatus.Detached).ToList();
        var sources = await states.SourcesOfAsync(shown, cancellationToken);
        var state = await states.OfAsync(shown, sources, cancellationToken);
        return shown.Select(s => new LiveSectionBadgeView(
            s.Id, s.Title, s.Mode, state[s.Id].State, s.LastChangedAt, s.SourceIds().Count(), SectionStates.CheckedAt(s, sources))).ToList();
    }
}

/// <summary>
/// The document's suggestions through the shared routes (C16.3): pending ones only at Comment and above. Guests get
/// guest-safe citations: name, quote, fetch time and whether it was verified, with the URL only for web page, RSS and
/// GitHub sources, never for API, manual or uploaded ones, whose URLs may carry tokens or point inside a network.
/// </summary>
public sealed record ListSharedSuggestionsQuery(string Sub, Guid DocumentId, SuggestionStatus? Status) : IRequest<IReadOnlyList<SuggestionView>>;

public sealed class ListSharedSuggestionsQueryValidator : AbstractValidator<ListSharedSuggestionsQuery>
{
    public ListSharedSuggestionsQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Status).IsInEnum();
    }
}

public sealed class ListSharedSuggestionsQueryHandler(
    IDocumentAccessResolver documentAccess,
    ISuggestionRepository suggestions,
    ISourceRepository sources,
    PublicSourceLinks links,
    SuggestionViewBuilder views) : IRequestHandler<ListSharedSuggestionsQuery, IReadOnlyList<SuggestionView>>
{
    public async Task<IReadOnlyList<SuggestionView>> Handle(ListSharedSuggestionsQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var list = await suggestions.ListByDocumentAsync(caller.Document.Id, request.Status, cancellationToken);
        if (!caller.CanComment)
            list = list.Where(s => !s.IsPending).ToList();
        var shown = await views.ViewsAsync(list, cancellationToken);
        return caller.IsGuest ? await GuestSafeAsync(shown, cancellationToken) : shown;
    }

    private async Task<IReadOnlyList<SuggestionView>> GuestSafeAsync(IReadOnlyList<SuggestionView> list, CancellationToken cancellationToken)
    {
        var urls = new Dictionary<(Guid SourceId, string Url), string?>();
        foreach (var cited in list.SelectMany(s => s.Edits).SelectMany(e => e.Citations).Where(c => c.SourceId is not null && c.Url is not null)
                     .GroupBy(c => c.SourceId!.Value))
        {
            var source = await sources.GetByIdAsync(cited.Key, cancellationToken);
            foreach (var url in cited.Select(c => c.Url!).Distinct())
                urls[(cited.Key, url)] = source is null ? null : await links.UrlAsync(source, url, cancellationToken);
        }

        return list.Select(s => s with
        {
            AlsoShownIn = 0,
            Edits = s.Edits.Select(e => e with
            {
                Citations = e.Citations.Select(c => c with
                {
                    SourceId = null,
                    SectionId = null,
                    Url = c is { SourceId: { } source, Url: { } url } ? urls[(source, url)] : null
                }).ToList()
            }).ToList()
        }).ToList();
    }
}

/// <summary>
/// The document exported as Markdown, HTML or DOCX through the shared routes (C16.3), at View or above. Exports are always
/// the accepted view. In HTML, the document's own images get signed URLs (C22); a DOCX file embeds them (C24.2).
/// </summary>
public sealed record ExportSharedDocumentQuery(string Sub, Guid DocumentId, CollabFormat Format) : IRequest<ExportedDocument>;

public sealed class ExportSharedDocumentQueryValidator : AbstractValidator<ExportSharedDocumentQuery>
{
    public ExportSharedDocumentQueryValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.Format).IsInEnum();
    }
}

public sealed class ExportSharedDocumentQueryHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentFileRepository files,
    ICollabClient collab,
    SignedFileUrls signed,
    Docx.DocxExportImages docxImages,
    Embeds.SectionEmbedResolver embeds) : IRequestHandler<ExportSharedDocumentQuery, ExportedDocument>
{
    public async Task<ExportedDocument> Handle(ExportSharedDocumentQuery request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(documentAccess, request.Sub, request.DocumentId, DocumentAccessLevel.View, cancellationToken);
        var exported = await embeds.ForExportAsync(caller, cancellationToken);
        return await DocumentExports.ExportAsync(collab, caller.Document, request.Format, signed, async (ids, ct) =>
        {
            var projection = exported.Projection;
            return (await files.ListInfoAsync(ids, ct)).Where(f => DocumentFileRules.BelongsTo(f, caller.Document, projection))
                .Select(f => f.Id).ToHashSet();
        }, cancellationToken, docxImages, exported, guest: caller.IsGuest);
    }
}
