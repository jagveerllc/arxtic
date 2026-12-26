using Jagveer.Platform.Contracts.Problems;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.PublicPages;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents.Embeds;

/// <summary>
/// What C42.5 decided for one embed: <see cref="Reason"/> null with the section, the caller on its document and its
/// render; otherwise only the reason.
/// </summary>
public sealed record EmbedResolution(
    Guid SectionId,
    EmbedReason? Reason,
    LiveSection? Section = null,
    DocumentCaller? OnSource = null,
    CollabSectionRender? Render = null)
{
    public bool Shown => Reason is null;

    public static EmbedResolution Unavailable(Guid sectionId, EmbedReason reason) => new(sectionId, reason);
}

/// <summary>An export's embedded sections (C42.3), and the image files their content shows that the export may show.</summary>
public sealed record ExportEmbeds(IReadOnlyDictionary<Guid, CollabEmbedContent> Embeds, IReadOnlySet<Guid> FileIds, Projection Projection);

/// <summary>
/// A public page's embeds (C42.5): each section's view by ID, with image URLs on the page's token, the hash the ETag
/// takes (null when the page shows none), and the image files the embeds show.
/// </summary>
public sealed record PublicPageEmbeds(IReadOnlyDictionary<string, PublicEmbedView> Views, string? Hash, IReadOnlySet<Guid> FileIds)
{
    public static readonly PublicPageEmbeds None = new(new Dictionary<string, PublicEmbedView>(), null, new HashSet<Guid>());
}

/// <summary>
/// Section renders in memory (C42.6 "cheap polls"), keyed by the section's document, the section and the view, and
/// valid while that document's stored <c>state_hash</c> is the one they were made from: a poll costs indexed reads,
/// and the collab service is asked only when the document's stored state changed. A section the render didn't find is
/// remembered too. Every caller's access is decided before the cache is consulted, and the content is the same reader
/// (or public) view for everyone who may see it, so the answer class needn't be part of the key. At most
/// <see cref="MaxEntries"/> renders and <see cref="MaxBytes"/> of JSON, the least recently used going first.
/// </summary>
public sealed class EmbedRenderCache
{
    public const int MaxEntries = 1000;
    public const long MaxBytes = 64L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Dictionary<(Guid, Guid, CollabRenderView), (string StateHash, CollabSectionRender? Render, long Size, long Used, long Expires)> _entries = [];
    private long _bytes;
    private long _clock;

    /// <summary>Whether a render made from <paramref name="stateHash"/> is held, and the render (null: the section wasn't found).</summary>
    public bool TryGet(Guid documentId, Guid sectionId, CollabRenderView view, string? stateHash, out CollabSectionRender? render)
    {
        lock (_lock)
        {
            render = null;
            if (stateHash is null || !_entries.TryGetValue((documentId, sectionId, view), out var entry) || entry.StateHash != stateHash || entry.Expires <= Environment.TickCount64)
                return false;
            _entries[(documentId, sectionId, view)] = entry with { Used = ++_clock };
            render = entry.Render;
            return true;
        }
    }

    public void Set(Guid documentId, Guid sectionId, CollabRenderView view, string? stateHash, CollabSectionRender? render)
    {
        if (stateHash is null)
            return;
        var size = (render?.Content.GetRawText().Length ?? 0) + (render?.RenderHash.Length ?? 0) + 64;
        lock (_lock)
        {
            Remove((documentId, sectionId, view));
            if (size > MaxBytes / 4)
                return;
            _entries[(documentId, sectionId, view)] = (stateHash, render, size, ++_clock, Environment.TickCount64 + 60_000);
            _bytes += size;
            while (_entries.Count > MaxEntries || _bytes > MaxBytes)
                Remove(_entries.MinBy(e => e.Value.Used).Key);
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    private void Remove((Guid, Guid, CollabRenderView) key)
    {
        if (_entries.Remove(key, out var old))
            _bytes -= old.Size;
    }
}

/// <summary>
/// The one place that decides what an embed shows (CONTRACTS C42.5), for the embed routes, both export handlers and
/// public pages. For a caller C who reached the host B, and a section S:
/// <list type="number">
/// <item>S unknown (and never seen in B's workspace), in another workspace than B's, or in B itself: not-available.</item>
/// <item>C's level on S's document A (<see cref="IDocumentAccessResolver"/>, the same rules as every document route)
/// is none: not-available.</item>
/// <item>A in the trash: source-in-trash for members, not-available for guests.</item>
/// <item>S detached, deleted, or not in A's view: section-removed for members, not-available for guests.</item>
/// <item>Otherwise collab's render of A cut down to S, in the reader view, whatever C's level on A, Edit included.</item>
/// </list>
/// Access is decided on every call, before <see cref="EmbedRenderCache"/> is consulted, so a share removed mid-session
/// takes effect at the next poll.
/// </summary>
public sealed class SectionEmbedResolver(
    IDocumentAccessResolver access,
    IDocumentRepository documents,
    IDocumentFileRepository files,
    IDocumentSharingRepository sharing,
    ILiveSectionRepository sections,
    ISectionEmbedRepository embeds,
    ICollabClient collab,
    EmbedRenderCache cache,
    TimeProvider time,
    ILogger<SectionEmbedResolver> logger)
{
    /// <summary>
    /// The most distinct sections an export or a public page resolves; any further embed shows the placeholder. A page
    /// can't make one request cost hundreds of renders.
    /// </summary>
    public const int MaxResolvedSections = 100;

    /// <summary>C42.5 for a signed-in caller who reached <paramref name="host"/>, once the host is known to embed the section.</summary>
    public async Task<EmbedResolution> ResolveAsync(DocumentCaller host, Guid sectionId, CancellationToken cancellationToken)
    {
        var section = await sections.GetByIdAsync(sectionId, cancellationToken);
        Guid sourceId;
        var removed = false;
        if (section is null)
        {
            // Deleted (or never there): the host's rows remember the document a section of its workspace was in.
            if (await embeds.GetSourceDocumentAsync(host.Document.Id, sectionId, cancellationToken) is not { } known)
                return EmbedResolution.Unavailable(sectionId, EmbedReason.NotAvailable);
            sourceId = known;
            removed = true;
        }
        else
        {
            if (section.WorkspaceId != host.Document.WorkspaceId)
                return EmbedResolution.Unavailable(sectionId, EmbedReason.NotAvailable);
            sourceId = section.DocumentId;
            removed = section.Status == LiveSectionStatus.Detached;
        }
        if (sourceId == host.Document.Id)
            return EmbedResolution.Unavailable(sectionId, EmbedReason.NotAvailable);

        var onSource = await access.ResolveAsync(host.User.Sub, sourceId, cancellationToken);
        if (onSource is null || onSource.Document.WorkspaceId != host.Document.WorkspaceId)
            return EmbedResolution.Unavailable(sectionId, EmbedReason.NotAvailable);
        var guest = host.IsGuest || onSource.IsGuest;
        if (onSource.Document.IsTrashed)
            return EmbedResolution.Unavailable(sectionId, guest ? EmbedReason.NotAvailable : EmbedReason.SourceInTrash);
        if (removed)
            return EmbedResolution.Unavailable(sectionId, guest ? EmbedReason.NotAvailable : EmbedReason.SectionRemoved);

        var render = await RenderAsync(onSource.Document.Id, sectionId, CollabRenderView.Reader, cancellationToken);
        return render is null
            ? EmbedResolution.Unavailable(sectionId, guest ? EmbedReason.NotAvailable : EmbedReason.SectionRemoved)
            : new EmbedResolution(sectionId, null, section, onSource, render);
    }

    /// <summary>
    /// The embeds an export of the caller's document carries (C42.3, C42.5 "Exports apply the same rules for the
    /// exporting caller"), from its stored projection; null when it lists none. Each section is resolved once, however
    /// often it is embedded.
    /// </summary>
    public async Task<ExportEmbeds> ForExportAsync(DocumentCaller caller, CancellationToken cancellationToken)
    {
        // Collab exports its live document, which can be ahead of the last debounced database flush.
        Projection projection;
        try { projection = await collab.GetProjectionAsync(caller.Document.Id, cancellationToken); }
        catch (CollabRequestException refusal) { throw refusal.ToProblem(); }
        var ids = projection.Embeds.Select(e => e.SectionId).Distinct().ToList();
        var resolved = new Dictionary<Guid, CollabEmbedContent>();
        var shown = new HashSet<(Guid File, Guid Source)>();
        foreach (var (sectionId, i) in ids.Select((id, i) => (id, i)))
        {
            var resolution = i < MaxResolvedSections ? await ResolveAsync(caller, sectionId, cancellationToken) : null;
            if (resolution is { Render: { } render })
            {
                resolved[sectionId] = CollabEmbedContent.Of(render.Content);
                foreach (var fileId in PublicPageReader.ImageFileIds(render.Content))
                    shown.Add((fileId, resolution.OnSource!.Document.Id));
            }
            else
                resolved[sectionId] = CollabEmbedContent.NotAvailable;
        }
        var fileIds = await EmbeddedFilesAsync(caller.Workspace.Id, shown, cancellationToken);
        return new ExportEmbeds(resolved, fileIds, projection);
    }

    /// <summary>
    /// The embeds of a public page (C42.5 "B's public page"), for anyone with its token: each <c>sectionEmbed</c> its
    /// render shows gets the section's public view, cut to it, only while the section's document has a live public page
    /// of its own (not revoked, not expired; outside the trash) and the section is attached in it, in the same
    /// workspace; otherwise <c>{unavailable: true}</c>, with no reason. Image file IDs become URLs on
    /// <paramref name="token"/>.
    /// </summary>
    public async Task<PublicPageEmbeds> ForPublicPageAsync(Document host, string token, JsonElement hostRender, CancellationToken cancellationToken)
    {
        var ids = EmbeddedSectionIds(hostRender);
        if (ids.Count == 0)
            return PublicPageEmbeds.None;
        var now = time.GetUtcNow().UtcDateTime;
        var known = (await sections.ListByIdsAsync(ids.Take(MaxResolvedSections).ToList(), cancellationToken)).ToDictionary(s => s.Id);
        var sourceIds = known.Values.Select(s => s.DocumentId).Distinct().ToList();
        var sources = (await documents.GetByIdsAsync(sourceIds, cancellationToken)).ToDictionary(d => d.Id);
        var published = new Dictionary<Guid, bool>();

        var views = new Dictionary<string, PublicEmbedView>(StringComparer.Ordinal);
        var hash = new StringBuilder();
        var shown = new HashSet<(Guid File, Guid Source)>();
        foreach (var sectionId in ids)
        {
            CollabSectionRender? render = null;
            if (known.TryGetValue(sectionId, out var section) && section.Status != LiveSectionStatus.Detached
                && section.WorkspaceId == host.WorkspaceId && section.DocumentId != host.Id
                && sources.TryGetValue(section.DocumentId, out var source) && !source.IsTrashed && source.PageHiddenAt is null
                && source.WorkspaceId == host.WorkspaceId)
            {
                if (!published.TryGetValue(source.Id, out var live))
                    published[source.Id] = live = await sharing.GetLiveLinkAsync(source.Id, LinkKind.Public, cancellationToken) is { } page && page.IsActiveAt(now);
                if (live)
                    render = await RenderAsync(source.Id, sectionId, CollabRenderView.Public, cancellationToken);
            }

            var key = sectionId.ToString("D");
            if (render is null)
            {
                views[key] = PublicEmbedView.NotShown;
                hash.Append(key).Append(":u\n");
                continue;
            }
            views[key] = new PublicEmbedView(section!.Title, PublicPageReader.WithImageUrls(render.Content, token), null);
            hash.Append(key).Append(':').Append(render.RenderHash).Append(':').Append(section.Title).Append('\n');
            foreach (var fileId in PublicPageReader.ImageFileIds(render.Content))
                shown.Add((fileId, section.DocumentId));
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash.ToString())));
        return new PublicPageEmbeds(views, digest, await EmbeddedFilesAsync(host.WorkspaceId, shown, cancellationToken));
    }

    // Check each image against the particular source that showed it. An editor controls image references,
    // so reading one section cannot grant access to attachments from other documents in the workspace.
    private async Task<HashSet<Guid>> EmbeddedFilesAsync(Guid workspaceId, HashSet<(Guid File, Guid Source)> shown, CancellationToken ct)
    {
        if (shown.Count == 0)
            return [];
        var info = await files.ListInfoAsync(shown.Select(pair => pair.File).Distinct().ToList(), ct);
        return info.Where(f => f.WorkspaceId == workspaceId && (f.DocumentId is not { } owner || shown.Contains((f.Id, owner))))
            .Select(f => f.Id).ToHashSet();
    }

    /// <summary>The sections a render's top-level <c>sectionEmbed</c> nodes show, each once, in document order.</summary>
    public static IReadOnlyList<Guid> EmbeddedSectionIds(JsonElement render)
    {
        var ids = new List<Guid>();
        if (render.ValueKind != JsonValueKind.Object || !render.TryGetProperty("content", out var children) || children.ValueKind != JsonValueKind.Array)
            return ids;
        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind == JsonValueKind.Object
                && child.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == ProjectionBlock.EmbedType
                && child.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object
                && attrs.TryGetProperty("sectionId", out var raw) && raw.ValueKind == JsonValueKind.String
                && Guid.TryParseExact(raw.GetString(), "D", out var id) && !ids.Contains(id))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// The section's render from the cache while its document's stored state is unchanged, else from the collab service;
    /// null when the view has no attached node for it (or the render can't be used).
    /// </summary>
    private async Task<CollabSectionRender?> RenderAsync(Guid documentId, Guid sectionId, CollabRenderView view, CancellationToken cancellationToken)
    {
        var stateHash = await documents.GetStateHashAsync(documentId, cancellationToken);
        if (cache.TryGet(documentId, sectionId, view, stateHash, out var cached))
            return cached;
        CollabSectionRender? render;
        try
        {
            render = await collab.RenderSectionAsync(documentId, view, sectionId, cancellationToken);
        }
        catch (CollabRequestException ex) when (ex.Kind is CollabErrorKind.SectionNotFound or CollabErrorKind.NotFound)
        {
            render = null;
        }
        catch (CollabRequestException ex)
        {
            // Too large to render, for instance: shown as unavailable rather than failing the host.
            logger.LogWarning("Couldn't render section {SectionId} of document {DocumentId} for an embed: {Message}", sectionId, documentId, ex.Message);
            return null;
        }
        if (render?.StateHash is not null && render.StateHash == stateHash)
            cache.Set(documentId, sectionId, view, stateHash, render);
        return render;
    }
}

/// <summary>The embed routes' answers (C42.6): the view of a resolution, its ETag, and the host's projection check.</summary>
public static class SectionEmbedViews
{
    /// <summary>
    /// The view and its ETag: <c>"&lt;renderHash&gt;.&lt;header&gt;"</c> for a shown section, where the header part
    /// hashes the title, the time and the source, so a renamed section or document is a change too; and
    /// <c>"u:&lt;reason&gt;"</c> for a placeholder.
    /// </summary>
    public static (string ETag, SectionEmbedView View) Build(EmbedResolution resolution, int pollSeconds)
    {
        if (resolution is not { Shown: true, Section: { } section, OnSource: { } onSource, Render: { } render })
        {
            var reason = resolution.Reason ?? EmbedReason.NotAvailable;
            return ($"\"u:{ReasonName(reason)}\"", new SectionEmbedView(
                resolution.SectionId, EmbedStatus.Unavailable, reason, null, null, null, null, null, pollSeconds));
        }
        var url = onSource.IsGuest
            ? SharingUrls.SharedDocument(onSource.Document.Id)
            : SharingUrls.MemberDocument(onSource.Workspace.Slug, onSource.Document.Id);
        var source = new EmbedSourceView(onSource.Document.Id, onSource.Document.Title, url);
        var header = $"{section.Title}\n{section.LastChangedAt:O}\n{source.DocumentId}\n{source.Title}\n{source.Url}";
        var etag = $"\"{render.RenderHash}.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(header)))[..16]}\"";
        return (etag, new SectionEmbedView(
            resolution.SectionId, EmbedStatus.Ok, null, section.Title, render.Content, render.RenderHash, section.LastChangedAt, source, pollSeconds));
    }

    public static string ReasonName(EmbedReason reason) => reason switch
    {
        EmbedReason.SourceInTrash => "source-in-trash",
        EmbedReason.SectionRemoved => "section-removed",
        _ => "not-available"
    };

    /// <summary>Whether <c>If-None-Match</c> holds <paramref name="etag"/> (or <c>*</c>).</summary>
    public static bool Matches(string? ifNoneMatch, string etag) =>
        !string.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch.Split(',').Select(t => t.Trim()).Any(t => t == etag || t == "*" || t == "W/" + etag);

    /// <summary>C42.5 step 2: the host's stored projection lists an embed of the section; otherwise not found.</summary>
    public static async Task RequireEmbeddedAsync(IDocumentRepository documents, Guid hostId, Guid sectionId, CancellationToken cancellationToken)
    {
        var projection = await documents.GetProjectionAsync(hostId, cancellationToken);
        if (projection is null || projection.Embeds.All(e => e.SectionId != sectionId))
            throw new RuleException(404, "Embedded section not found.");
    }
}
