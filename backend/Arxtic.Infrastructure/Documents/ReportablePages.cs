using System.Security.Cryptography;
using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Embeds;
using Arxtic.Application.Documents.Files;
using Arxtic.Application.Documents.PublicPages;
using Arxtic.Application.Documents.Sharing;
using Arxtic.Domain.Documents;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Users;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime;
using Jagveer.Platform.Runtime.Accounts;

namespace Arxtic.Infrastructure.Documents;

/// <summary>
/// What people can report here (CONTRACTS C21): a public page, by the token in its address. Accounts has the queue and
/// decides. A decision is about the document, so publishing it again doesn't bring the page back, and one about a person or
/// Team closes all of their pages. A page doesn't say whose it is, so the app has no profiles.
/// </summary>
public sealed class ReportablePages(
    UsersDbContext users, PublicPageReader reader, SectionEmbedResolver embeds,
    IWorkspaceRepository publishers, IDocumentFileRepository files, FileStore store, AppInstance app,
    IDocumentSharingRepository sharing, AppSecret secret) : IReportableContent
{
    private const string PageKind = "page";
    private const string ProfileKind = "profile";
    private const int MaxImages = 4;
    private const int MaxImageBytes = 300 * 1024;

    // Only the authenticated Support handler can start with a document ID. Reopen the current
    // public link through the normal reader so expiry, withdrawal, holds and plan checks still apply.
    async Task<ReportedItem?> IReportableContent.CopyForReviewAsync(string kind, string id, string reviewer, CancellationToken ct)
    {
        if (kind != PageKind || !Guid.TryParseExact(id, "D", out var document) ||
            await sharing.GetLiveLinkAsync(document, LinkKind.Public, ct) is not { } link ||
            secret.Open(StoredSecrets.DocumentLink, link.Id, link.StoredToken) is not { } token)
            return null;
        return await CopyAsync(kind, token, reviewer, ct);
    }

    public async Task<ReportedItem?> CopyAsync(string kind, string id, string reporterSub, CancellationToken ct)
    {
        if (kind != PageKind)
            return null;
        try
        {
            var (_, document) = await reader.OpenAsync(id, ct);
            var render = await reader.RenderAsync(document, ct);
            var embedded = await embeds.ForPublicPageAsync(document, id, render.Content, ct);
            var workspace = await publishers.GetByIdAsync(document.WorkspaceId, ct);
            return new ReportedItem(PageKind, $"{document.Id:D}", Version(document.Title, render.RenderHash, embedded.Hash), app.PublicUrl)
            {
                Author = new ReportedAuthor(WorkspaceId: workspace!.ExternalId),
                Title = document.Title.Replace(id, "[page]", StringComparison.Ordinal),
                Text = PublicPageText.Of(render.Content, embedded.Views).Replace(id, "[page]", StringComparison.Ordinal),
                Images = await ImagesAsync(document, PublicPageReader.ImageFileIds(render.Content), embedded.FileIds, ct)
            };
        }
        catch (LinkNotFoundException)
        {
            return null;
        }
    }

    public Task SetHiddenAsync(ReportDecision decision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DateTime? at = decision.Hidden ? decision.DecidedAt.UtcDateTime : null;
        if (decision.Kind == PageKind && Guid.TryParseExact(decision.ItemId, "D", out var id))
            users.SetPageVisibility(id, at);
        else if (decision.Kind == ProfileKind)
            users.SetPublisherVisibility(decision.ItemId, at);
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<ReportedImage>> ImagesAsync(Document document, IEnumerable<Guid> ids, IReadOnlySet<Guid> embedded, CancellationToken ct)
    {
        var small = (await files.ListInfoAsync([.. ids.Union(embedded)], ct))
            .Where(f => DocumentFileRules.InScope(f, document) || embedded.Contains(f.Id))
            .Where(f => f.WorkspaceId == document.WorkspaceId && f.SizeBytes <= MaxImageBytes && f.ContentType is FileTypes.Png or FileTypes.Jpeg or FileTypes.Webp)
            .Take(MaxImages);
        var images = new List<ReportedImage>();
        foreach (var info in small)
        {
            if (await files.GetByIdAsync(info.Id, ct) is not { } file)
                continue;
            await using var content = await store.OpenReadAsync(file, ct);
            using var bytes = new MemoryStream();
            await content.CopyToAsync(bytes, ct);
            images.Add(new ReportedImage(file.ContentType, bytes.ToArray()));
        }
        return images;
    }

    /// <summary>Changes whenever something that visitors see does.</summary>
    private static string Version(params string?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)))[..32];
}
