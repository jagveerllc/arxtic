using Jagveer.Platform.Accounts.Client;
using Jagveer.Platform.Contracts.Problems;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.Workspaces.Activity;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Runtime.SignIn;
using MediatR;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.PublicPages;

/// <summary>The <c>Public</c> configuration section: public pages (CONTRACTS C21).</summary>
public sealed class PublicPagesOptions
{
    public const string SectionName = "Public";

    /// <summary>Requests to <c>/api/public/**</c> per client address and minute, then 429.</summary>
    public int RequestsPerMinutePerIp { get; set; } = 120;

    /// <summary>How often an open public page checks for changes, in seconds: 10 to 300.</summary>
    public int PollSeconds { get; set; } = 30;
}

public sealed class PublicPagesOptionsValidator : IValidateOptions<PublicPagesOptions>
{
    public ValidateOptionsResult Validate(string? name, PublicPagesOptions options)
    {
        var failures = new List<string>();
        if (options.RequestsPerMinutePerIp < 1)
            failures.Add("Public:RequestsPerMinutePerIp must be 1 or more.");
        if (options.PollSeconds is < 10 or > 300)
            failures.Add("Public:PollSeconds must be 10 to 300.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// What a public page shows (C21 <c>PublicPageView</c>): no user, workspace, document id or project. Images in
/// <see cref="Content"/> have their <c>fileId</c> rewritten to <c>/api/public/{token}/files/{fileId}</c>.
/// <see cref="Embeds"/> (C42.5) gives each embedded section's public view, or <c>{unavailable: true}</c>, by section ID.
/// </summary>
public sealed record PublicPageView(
    string Title,
    DateTime UpdatedAt,
    JsonElement Content,
    IReadOnlyList<PublicSectionView> Sections,
    IReadOnlyList<PublicCitationView>? Citations,
    int PollSeconds,
    IReadOnlyDictionary<string, PublicEmbedView> Embeds)
{
    /// <summary>When someone last verified the document (C12.2), with no name; null when nobody has.</summary>
    public DateTime? LastVerifiedAt { get; init; }
}

/// <summary>
/// A live section on the page: when its text last changed, when all its sources were last read (to the hour, so that a
/// check alone rarely makes a new page), and whether a change waits for review, when the publisher shows that.
/// </summary>
public sealed record PublicSectionView(Guid SectionId, string Title, DateTime? LastChangedAt, DateTime? CheckedAt, bool UnderReview);

/// <summary>A source the page's live sections read: its name, its URL only for public kinds, and its last fetch.</summary>
public sealed record PublicCitationView(string Name, string? Url, DateTime? FetchedAt);

/// <summary>A public page answer: its ETag, and the view unless the caller's copy is still current.</summary>
public sealed record PublicPageResult(string ETag, PublicPageView? View);

/// <summary>
/// Public renders in memory, one per document, keyed by the stored <c>state_hash</c> it was made from: a poll costs one
/// indexed read, and the collab service is asked only when the stored state changed. At most <see cref="MaxEntries"/>
/// documents and <see cref="MaxBytes"/> of JSON in all, the least recently used going first; unpublishing drops one.
/// </summary>
public sealed class PublicRenderCache
{
    public const int MaxEntries = 500;

    /// <summary>The most render JSON held in all (UTF-16 characters, about bytes for this JSON).</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, (string StateHash, CollabRender Render, long Size, long Used, long Expires)> _entries = [];
    private long _bytes;
    private long _clock;

    public CollabRender? Get(Guid documentId, string? stateHash)
    {
        lock (_lock)
        {
            if (stateHash is null || !_entries.TryGetValue(documentId, out var entry) || entry.StateHash != stateHash || entry.Expires <= Environment.TickCount64)
                return null;
            _entries[documentId] = entry with { Used = ++_clock };
            return entry.Render;
        }
    }

    public void Set(Guid documentId, string? stateHash, CollabRender render)
    {
        if (stateHash is null)
            return;
        var size = render.Content.GetRawText().Length + render.RenderHash.Length;
        lock (_lock)
        {
            Remove(documentId);
            if (size > MaxBytes / 4)
                return;
            _entries[documentId] = (stateHash, render, size, ++_clock, Environment.TickCount64 + 60_000);
            _bytes += size;
            while (_entries.Count > MaxEntries || _bytes > MaxBytes)
                Remove(_entries.MinBy(e => e.Value.Used).Key);
        }
    }

    public void Drop(Guid documentId)
    {
        lock (_lock)
            Remove(documentId);
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    private void Remove(Guid documentId)
    {
        if (_entries.Remove(documentId, out var old))
            _bytes -= old.Size;
    }
}

/// <summary>
/// Opens a public page by its token (C21): unknown, revoked or expired, a document in the trash, a deleted workspace,
/// one that doesn't include Arxtic, a plan that today lacks <c>public_pages</c>, or a page or a publisher that a moderator
/// hid are all 404 <c>link-not-found</c>.
/// </summary>
public sealed class PublicPageReader(
    IDocumentSharingRepository sharing,
    IDocumentRepository documents,
    IWorkspaceRepository workspaces,
    ICollabClient collab,
    IOptions<SharingOptions> settings,
    PublicRenderCache cache,
    TimeProvider time)
{
    public async Task<(DocumentLink Page, Document Document)> OpenAsync(string token, CancellationToken cancellationToken)
    {
        if (!settings.Value.PublicPages || !SecretTokens.IsWellFormed(token, string.Empty))
            throw new LinkNotFoundException();
        var page = await sharing.GetLinkByTokenAsync(token, cancellationToken);
        if (page is null || page.Kind != LinkKind.Public || !page.IsActiveAt(time.GetUtcNow().UtcDateTime))
            throw new LinkNotFoundException();
        var document = await documents.GetByIdAsync(page.DocumentId, cancellationToken);
        var workspace = document is null ? null : await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken);
        if (document is null || document.IsTrashed || document.PageHiddenAt is not null
            || workspace is null || workspace.IsDeleted || workspace.HiddenAtUtc is not null
            || !workspace.PlanAt(time).HasFeature(EntitlementKeys.Features.PublicPages))
            throw new LinkNotFoundException();
        return (page, document);
    }

    /// <summary>The document's public render, from the cache while the stored state is unchanged.</summary>
    public async Task<CollabRender> RenderAsync(Document document, CancellationToken cancellationToken)
    {
        var stateHash = await documents.GetStateHashAsync(document.Id, cancellationToken);
        if (cache.Get(document.Id, stateHash) is { } cached)
            return cached;
        CollabRender render;
        try
        {
            render = await collab.RenderPublicAsync(document.Id, cancellationToken);
        }
        catch (CollabRequestException)
        {
            // Gone, or too large to render: nothing to show.
            throw new LinkNotFoundException();
        }
        // The document may be open and further than what is stored.
        if (render.StateHash == stateHash)
            cache.Set(document.Id, stateHash, render);
        return render;
    }

    /// <summary>
    /// The page's ETag: the render's hash, the page's settings version and the hash of what stands around the content
    /// (C21: the title, the live sections and the citations shown), so a rename or a new fetch refreshes the page; with
    /// embedded sections the hash of what each shows (C42.5), so an accept in an embedded document does too, and once
    /// the document was verified the time of that (C12.2).
    /// </summary>
    public static string ETag(
        CollabRender render, DocumentLink page, string title, IReadOnlyList<PublicSectionView> sections,
        IReadOnlyList<PublicCitationView>? citations, PublicPageEmbeds? embeds = null, DateTime? verifiedAt = null)
    {
        var around = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { title, sections, citations }));
        var tag = $"{render.RenderHash}.{page.SettingsVersion}.{Convert.ToHexStringLower(around)[..16]}";
        if (embeds?.Hash is { } hash)
            tag += $".{hash}";
        if (verifiedAt is { } at)
            tag += $".v{new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}";
        return $"\"{tag}\"";
    }

    /// <summary>The valid file ids of the render's images: a document, or a list of blocks (an embedded section's).</summary>
    public static IReadOnlySet<Guid> ImageFileIds(JsonElement content)
    {
        var ids = new HashSet<Guid>();
        Walk(content);
        return ids;

        void Walk(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray())
                    Walk(child);
            }
            else if (node.ValueKind == JsonValueKind.Object)
            {
                if (node.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "image"
                    && node.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                    && attrs.TryGetProperty("fileId", out var fileId) && fileId.ValueKind == JsonValueKind.String
                    && Guid.TryParseExact(fileId.GetString(), "D", out var id))
                    ids.Add(id);
                if (node.TryGetProperty("content", out var children) && children.ValueKind == JsonValueKind.Array)
                    foreach (var child in children.EnumerateArray())
                        Walk(child);
            }
        }
    }

    /// <summary>The render with every image's <c>fileId</c> turned into its URL on the page's token (an invalid one dropped).</summary>
    public static JsonElement WithImageUrls(JsonElement content, string token)
    {
        var root = JsonNode.Parse(content.GetRawText(), null, new JsonDocumentOptions { MaxDepth = 512 })!;
        Rewrite(root);
        return JsonSerializer.SerializeToElement(root, new JsonSerializerOptions { MaxDepth = 512 });

        void Rewrite(JsonNode? node)
        {
            if (node is JsonArray list)
            {
                foreach (var child in list)
                    Rewrite(child);
                return;
            }
            if (node is not JsonObject obj)
                return;
            if (obj["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "image" && obj["attrs"] is JsonObject attrs)
            {
                attrs["fileId"] = attrs["fileId"] is JsonValue fileId && fileId.TryGetValue<string>(out var raw) && Guid.TryParseExact(raw, "D", out var id)
                    ? $"/api/public/{token}/files/{id:D}"
                    : null;
            }
            if (obj["content"] is JsonArray children)
                foreach (var child in children)
                    Rewrite(child);
        }
    }
}

/// <summary>
/// A public page (C21 <c>GET /api/public/{token}</c>), for anyone with its token. With a matching
/// <see cref="IfNoneMatch"/>, only the ETag (the endpoint answers 304).
/// </summary>
public sealed record GetPublicPageQuery(string Token, string? IfNoneMatch) : IRequest<PublicPageResult>;

public sealed class GetPublicPageQueryHandler(
    PublicPageReader reader,
    ILiveSectionRepository sections,
    SectionStates states,
    SectionEmbedResolver embedResolver,
    IDocumentReviewRepository reviews,
    IOptions<PublicPagesOptions> options) : IRequestHandler<GetPublicPageQuery, PublicPageResult>
{
    public async Task<PublicPageResult> Handle(GetPublicPageQuery request, CancellationToken cancellationToken)
    {
        var (page, document) = await reader.OpenAsync(request.Token, cancellationToken);
        var render = await reader.RenderAsync(document, cancellationToken);
        // ---- Embedded sections (CONTRACTS C42.5): each shown only while its own document has a live public page.
        var embeds = await embedResolver.ForPublicPageAsync(document, request.Token, render.Content, cancellationToken);
        var verifiedAt = (await reviews.GetManyAsync([document.Id], cancellationToken)).GetValueOrDefault(document.Id)?.VerifiedAt;
        var live = (await sections.ListByDocumentAsync(document.Id, cancellationToken)).Where(s => s.Status != LiveSectionStatus.Detached).ToList();
        var read = await states.SourcesOfAsync(live, cancellationToken);
        var shown = live.Select(s => new PublicSectionView(
            s.Id, s.Title, s.LastChangedAt, ToTheHour(SectionStates.CheckedAt(s, read)), page.ShowWaiting && s.State == LiveSectionState.ChangesWaiting)).ToList();
        var citations = page.ShowCitations ? Citations(live, read) : null;
        var etag = PublicPageReader.ETag(render, page, document.Title, shown, citations, embeds, verifiedAt);
        if (IfNoneMatchMatches(request.IfNoneMatch, etag))
            return new PublicPageResult(etag, null);

        return new PublicPageResult(etag, new PublicPageView(
            document.Title,
            document.LastEditedAt ?? document.UpdatedAt,
            PublicPageReader.WithImageUrls(render.Content, request.Token),
            shown,
            citations,
            options.Value.PollSeconds,
            embeds.Views) { LastVerifiedAt = verifiedAt });
    }

    /// <summary>So that open pages hear of a check once an hour, not at every one.</summary>
    private static DateTime? ToTheHour(DateTime? at) => at?.AddTicks(-(at.Value.Ticks % TimeSpan.TicksPerHour));

    /// <summary>The enabled sources of the live sections, each once: name, a public URL, the last successful fetch.</summary>
    private static List<PublicCitationView> Citations(IReadOnlyList<LiveSection> live, IReadOnlyDictionary<Guid, Source> read) =>
        live.SelectMany(s => s.SourceIds()).Distinct().Select(id => read.GetValueOrDefault(id)).OfType<Source>()
            .Select(source => new PublicCitationView(source.Name, PublicUrl(source), source.LastFetchedAtUtc)).ToList();

    /// <summary>
    /// Web pages, feeds and GitHub repositories only (never API, manual or uploaded sources, whose URLs may carry tokens
    /// or point inside a network), http(s), without credentials, query or fragment.
    /// </summary>
    public static string? PublicUrl(Source source)
    {
        try
        {
            using var config = JsonDocument.Parse(source.ConnectionConfig ?? "{}");
            string? Get(string key) => config.RootElement.ValueKind == JsonValueKind.Object
                ? config.RootElement.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)).Value
                    is { ValueKind: JsonValueKind.String } value ? value.GetString() : null
                : null;
            var raw = source.ConnectorType switch
            {
                ConnectorType.WebPage => Get("url"),
                ConnectorType.Rss => Get("feedUrl"),
                ConnectorType.GitHub when Get("owner") is { } owner && Get("repo") is { } repo =>
                    $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}",
                _ => null
            };
            if (raw is null || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return null;
            return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IfNoneMatchMatches(string? header, string etag) =>
        !string.IsNullOrEmpty(header) && header.Split(',').Select(t => t.Trim()).Any(t => t == etag || t == "*" || t == "W/" + etag);
}

/// <summary>
/// An image on a public page (C21 <c>GET /api/public/{token}/files/{fileId}</c>): only a PNG, JPEG, GIF or WebP of
/// the document's workspace that its current public render shows, or an embedded section it currently shows (C42.5).
/// Anything else is not found.
/// </summary>
public sealed record GetPublicFileQuery(string Token, Guid FileId) : IRequest<FileDownload>;

public sealed class GetPublicFileQueryHandler(
    PublicPageReader reader, IDocumentFileRepository files, FileDownloads downloads, SectionEmbedResolver embedResolver)
    : IRequestHandler<GetPublicFileQuery, FileDownload>
{
    private static readonly IReadOnlySet<string> Images = new HashSet<string>(StringComparer.Ordinal)
    {
        FileTypes.Png, FileTypes.Jpeg, FileTypes.Gif, FileTypes.Webp
    };

    public async Task<FileDownload> Handle(GetPublicFileQuery request, CancellationToken cancellationToken)
    {
        var (_, document) = await reader.OpenAsync(request.Token, cancellationToken);
        var render = await reader.RenderAsync(document, cancellationToken);
        var info = (await files.ListInfoAsync([request.FileId], cancellationToken)).SingleOrDefault();
        if (info is null || info.WorkspaceId != document.WorkspaceId || !Images.Contains(info.ContentType))
            throw new RuleException(404, "File not found.");
        var shownHere = DocumentFileRules.InScope(info, document) && PublicPageReader.ImageFileIds(render.Content).Contains(info.Id);
        if (!shownHere && !(await embedResolver.ForPublicPageAsync(document, request.Token, render.Content, cancellationToken)).FileIds.Contains(info.Id))
            throw new RuleException(404, "File not found.");
        var file = await files.GetByIdAsync(info.Id, cancellationToken) ?? throw new RuleException(404, "File not found.");
        return await downloads.OpenAsync(file, member: false, cancellationToken);
    }
}

/// <summary>
/// Publishes the document as a public page, or changes it (C16.3 <c>PUT documents/{id}/public-page</c>): Owners and
/// Admins, outside the trash, and the plan needs <c>public_pages</c> (402). A person or Team whose profile a moderator hid,
/// in whichever app, publishes nothing (403 <c>profile-hidden</c>). A page that expired is replaced by a new one with a new
/// URL.
/// </summary>
public sealed record SetPublicPageCommand(
    string Sub, string WorkspaceSlug, Guid DocumentId, bool ShowCitations, bool ShowWaiting, DateTimeOffset? ExpiresAt)
    : IRequest<PublicPageLinkView>;

public sealed class SetPublicPageCommandValidator : AbstractValidator<SetPublicPageCommand>
{
    public SetPublicPageCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class SetPublicPageCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    SharingViewBuilder views,
    ProfileClient profiles,
    PublicRenderCache cache,
    IWorkspaceActivityLog activity,
    IOptions<SharingOptions> settings,
    TimeProvider time) : IRequestHandler<SetPublicPageCommand, PublicPageLinkView>
{
    public async Task<PublicPageLinkView> Handle(SetPublicPageCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        PublicPageRules.RequirePublish(caller);
        if (caller.Document.IsTrashed)
            throw new DocumentInTrashException();
        if (!settings.Value.PublicPages)
            throw new RuleException(404, "Public pages are disabled on this instance.");
        caller.Workspace.PlanAt(time).Require(EntitlementKeys.Features.PublicPages);
        // Asked each time: the decision can be older than their first visit here.
        if ((await profiles.KnowAsync([caller.Workspace.ExternalId], cancellationToken)).Any(profile => profile.Hidden))
            throw new ProfileHiddenException();

        DocumentLink? page = null;
        (bool ShowCitations, bool ShowWaiting, DateTime? ExpiresAt)? kept = null;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            var expiresAt = ShareRules.ValidExpiry(request.ExpiresAt, now);
            page = await sharing.GetLiveLinkAsync(caller.Document.Id, LinkKind.Public, ct);
            kept = null;
            if (page is not null && page.IsExpiredAt(now))
            {
                page.Revoke(now);
                page = null;
            }
            if (page is null)
            {
                var token = SecretTokens.Create(string.Empty);
                page = DocumentLink.PublicPage(caller.Document, token, SecretTokens.Hash(token), request.ShowCitations, request.ShowWaiting, expiresAt, caller.User.Id, now);
                await sharing.AddLinkAsync(page, ct);
            }
            else
            {
                kept = (page.ShowCitations, page.ShowWaiting, page.ExpiresAt);
                page.ChangePage(request.ShowCitations, request.ShowWaiting, expiresAt, now);
            }
            await sharing.SaveChangesAsync(ct);
        }, cancellationToken);

        cache.Drop(caller.Document.Id);
        if (kept != (page!.ShowCitations, page.ShowWaiting, page.ExpiresAt))
            await activity.RecordAsync(new ActivityEntry(
                caller.Workspace.Id, kept is null ? WorkspaceActions.PagePublished : WorkspaceActions.PageChanged, caller.User.Id)
            {
                Target = ActivityTarget.Of(caller.Document)
            }, cancellationToken);
        return await views.PageViewAsync(page, cancellationToken);
    }
}

/// <summary>
/// Unpublishes the document's public page (C16.3 <c>DELETE documents/{id}/public-page</c>): Owners and Admins, in the
/// trash too. Its URL stops working at once; publishing again makes a new one. Nothing to unpublish is fine.
/// </summary>
public sealed record UnpublishCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class UnpublishCommandValidator : AbstractValidator<UnpublishCommand>
{
    public UnpublishCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty();
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class UnpublishCommandHandler(
    IDocumentAccessResolver documentAccess,
    IDocumentSharingRepository sharing,
    PublicRenderCache cache,
    IWorkspaceActivityLog activity,
    TimeProvider time) : IRequestHandler<UnpublishCommand>
{
    public async Task Handle(UnpublishCommand request, CancellationToken cancellationToken)
    {
        var caller = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        PublicPageRules.RequirePublish(caller);
        var unpublished = false;
        await sharing.ExecuteLockedAsync(caller.Workspace.Id, async ct =>
        {
            unpublished = false;
            if (await sharing.GetLiveLinkAsync(caller.Document.Id, LinkKind.Public, ct) is { } page)
            {
                page.Revoke(time.GetUtcNow().UtcDateTime);
                await sharing.SaveChangesAsync(ct);
                unpublished = true;
            }
        }, cancellationToken);
        cache.Drop(caller.Document.Id);
        if (unpublished)
            await activity.RecordAsync(new ActivityEntry(caller.Workspace.Id, WorkspaceActions.PageUnpublished, caller.User.Id)
            {
                Target = ActivityTarget.Of(caller.Document)
            }, cancellationToken);
    }
}

public static class PublicPageRules
{
    /// <summary>Publishing is for Owners and Admins: a page on the open internet is a bigger step than sharing.</summary>
    public static void RequirePublish(DocumentCaller caller)
    {
        if (caller.Role?.Allows(WorkspacePermission.ManageSettings) != true)
            throw new RuleException(403, "Only Owners and Admins can publish a document.");
    }
}
